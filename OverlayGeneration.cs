using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

internal sealed class OverlayRenderer : IDisposable
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private const long Second = TimeSpan.TicksPerSecond;

    internal sealed class Generation
    {
        internal OverlayControl.Settings Settings;
        internal long UtcMinute;
        internal readonly PreparedFrame[] Frames;
        internal int Bytes, Readers;
        internal HardwareReading Reading;

        internal Generation(int count)
        {
            Frames = new PreparedFrame[count];
            Bytes = EmptyBytes;
        }

        internal int EmptyBytes { get { return Frames.Length * IntPtr.Size + 128; } }

        internal void ClearFrames()
        {
            Array.Clear(Frames, 0, Frames.Length);
            Bytes = EmptyBytes;
        }
    }

    internal struct FrameLease
    {
        internal readonly PreparedFrame Frame;
        internal readonly PreparedFrame Background;
        internal readonly HardwareReading Reading;
        private readonly OverlayRenderer renderer;
        private readonly Generation owner;

        internal FrameLease(PreparedFrame frame, OverlayRenderer renderer = null, Generation owner = null,
            PreparedFrame background = null)
        {
            Frame = frame;
            Background = background ?? frame;
            Reading = owner == null ? HardwareReading.Unavailable : owner.Reading;
            this.renderer = renderer;
            this.owner = owner;
        }

        internal void Release()
        {
            if (owner != null) renderer.Release(owner);
        }

        internal bool TryRetain()
        {
            return owner == null || renderer.TryRetain(owner);
        }
    }

    private sealed class RenderError
    {
        internal readonly OverlayControl.Settings Settings;
        internal readonly string Message;

        internal RenderError(OverlayControl.Settings settings, string message)
        {
            Settings = settings;
            Message = message;
        }
    }

    private readonly PreparedMedia media;
    private readonly OverlayControl control;
    private readonly int fps, budget, resident;
    private readonly CancellationToken stop;
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private readonly WaitHandle[] signals;
    private readonly Thread thread;
    private readonly object gate = new object();
    private readonly Generation first, second;
    private Generation active;
    private RenderError failure;
    private bool disposed, waitingForSlot;
    private bool reclaim;

    internal OverlayRenderer(PreparedMedia media, int fps, OverlayControl control, CancellationToken stop)
    {
        this.media = media;
        this.control = control;
        this.stop = stop;
        this.fps = fps;
        resident = media.Count * 16;
        foreach (PreparedFrame frame in media.Frames) resident += frame.ResidentBytes;
        budget = DirtyJpeg.MaxWorkingBytes - resident - DirtyJpeg.ScratchAllowance;
        first = new Generation(media.Count);
        second = new Generation(media.Count);
        signals = new WaitHandle[] { stop.WaitHandle, wake };
        thread = new Thread(Render) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "TRCC Mini Clock" };
        thread.Start();
    }

    internal FrameLease Select(int index, OverlayControl.Settings settings)
    {
        // Only publication and reference counts take this lock. Composition and
        // synchronous WinUSB I/O never hold it.
        lock (gate)
        {
            Generation current = active;
            if (current == null || (settings.Options & OverlayControl.Visible) == 0)
                return new FrameLease(media.Frames[index]);
            current.Readers++;
            return new FrameLease(current.Frames[index], this, current, media.Frames[index]);
        }
    }

    private void Release(Generation slot)
    {
        lock (gate)
        {
            slot.Readers--;
            if (waitingForSlot && slot.Readers == 0 && slot != active && !disposed) wake.Set();
        }
    }

    private bool TryRetain(Generation slot)
    {
        if (!Monitor.TryEnter(gate)) return false;
        try
        {
            if (disposed) return false;
            slot.Readers++;
            return true;
        }
        finally { Monitor.Exit(gate); }
    }

    private Generation Writable(OverlayControl.Settings settings)
    {
        while (!Interrupted(settings))
        {
            lock (gate)
            {
                if (first != active && first.Readers == 0) return first;
                if (second != active && second.Readers == 0) return second;
                waitingForSlot = true;
            }
            try { WaitHandle.WaitAny(signals); }
            finally { lock (gate) waitingForSlot = false; }
        }
        return null;
    }

    private void ClearActive()
    {
        lock (gate)
        {
            active = null;
            // A lease owns its packet directly. Detach the two frame tables
            // without mutating any packet still being read.
            first.ClearFrames();
            second.ClearFrames();
        }
    }

    internal string Failure(OverlayControl.Settings settings)
    {
        RenderError problem = Volatile.Read(ref failure);
        return problem != null && problem.Settings == settings ? problem.Message : null;
    }

    internal void Refresh() { wake.Set(); }
    private bool Stopped { get { return Volatile.Read(ref disposed) || stop.IsCancellationRequested; } }
    private bool Interrupted(OverlayControl.Settings settings) { return Stopped || control.Current != settings; }
    private static long UtcMinute(long ticks) { return ticks - ticks % Minute; }

    private void Render()
    {
        OverlayControl.Settings settings = null;
        HardwareSampler sensors = null;
        DirtyJpeg dirty = null;
        ClockPainter fallback = null;
        string fallbackReason = null;
#if OVERLAY_BENCHMARK
        if (OverlayBenchmark.Legacy) fallbackReason = "GDI+-Vergleich";
#endif
        int prepared = 0;
        var plan = new FramePlan(media, fps);
        long initialization = 0;
        try
        {
            while (!Stopped)
            {
                settings = control.Current;
                bool hardware = (settings.Options & OverlayControl.SampledHardware) != 0;
                if (!hardware && sensors != null)
                {
                    sensors.Dispose();
                    sensors = null;
                }
                if (sensors != null) sensors.Configure(settings.Options);
                if ((settings.Options & OverlayControl.Visible) == 0)
                {
                    WaitHandle.WaitAny(signals);
                    continue;
                }
                try
                {
                    if (fallbackReason == null)
                    {
                        int nextLayout = settings.Options & (OverlayControl.Visible |
                            ((settings.Options & OverlayControl.Time) != 0 ? OverlayControl.Date : 0));
                        if (dirty != null && dirty.SetGeometry(nextLayout, settings.Layout, settings.Design))
                        {
                            reclaim = true;
                            prepared = 0;
                        }
                        if (dirty == null)
                        {
                            Report(settings, "Overlay wird vorbereitet …");
                            initialization = Stopwatch.GetTimestamp();
                            int cacheMode = 1;
#if PHASE66_BENCHMARK
                            cacheMode = OverlayBenchmark.CacheMode;
#endif
                            dirty = new DirtyJpeg(media.Count, nextLayout, cacheMode, settings.Layout, settings.Design);
                        }
                        if (prepared < plan.Unique.Length)
                        {
                            if(prepared==0)
                            {
                                var estimate=new OverlayMemoryPlan(settings);
                                long reserved=estimate.SceneBytes+first.EmptyBytes+second.EmptyBytes;
                                foreach(int index in plan.Unique)reserved+=estimate.FrameBytes(media.Frames[index]);
                                dirty.LimitBgr((int)Math.Max(0,budget-reserved),estimate.SceneBytes);
                            }
                            while (prepared < plan.Unique.Length && !Interrupted(settings))
                            {
                                int index = plan.Unique[prepared];
                                dirty.Prepare(index, media.Frames[index], budget - first.Bytes - second.Bytes);
                                prepared++;
                            }
                            if (prepared == plan.Unique.Length)
                                TransferMetrics.Log.DirtyPrepared(TransferMetrics.Micros(Stopwatch.GetTimestamp() - initialization),
                                    prepared, dirty.CacheBytes);
                            if (Interrupted(settings)) continue;
                        }
                    }
                    else if (fallback == null)
                        fallback = new ClockPainter();

                    int interval = OverlayControl.IntervalSeconds(settings.Options);
                    if (fallback != null)
                    {
#if OVERLAY_BENCHMARK
                        if (!OverlayBenchmark.Legacy)
#endif
                        interval = Math.Max(30, interval);
                        Report(settings, "Overlay im GDI+-Rückfall. " + fallbackReason +
                            (hardware ? " Hardwareintervall " + interval + " Sekunden." : ""));
                    }
                    else
                        Report(settings, null);
                    if (hardware && sensors == null) sensors = new HardwareSampler();
                    RenderSchedule(settings, plan, dirty, fallback, sensors, interval);
                }
                catch (Exception error)
                {
                    if (Interrupted(settings)) continue;
                    if (dirty != null)
                    {
                        dirty.Dispose();
                        dirty = null;
                        prepared = 0;
                    }
                    ClearActive();
                    if(error is JpegPipelineException && !media.Animated)
                    {
                        fallbackReason=error.Message;
                        continue;
                    }
                    Report(settings, "Overlay nicht verfügbar. " + error.Message);
                    while (!Interrupted(settings))
                        WaitHandle.WaitAny(signals);
                }
            }
        }
        catch (Exception error)
        {
            if (!Stopped)
            {
                ClearActive();
                Report(settings ?? control.Current, "Overlay nicht verfügbar. " + error.Message);
            }
        }
        finally
        {
            if (dirty != null) dirty.Dispose();
            if (fallback != null) fallback.Dispose();
            if (sensors != null) sensors.Dispose();
        }
    }

    private void Report(OverlayControl.Settings settings, string text)
    {
        RenderError previous = Volatile.Read(ref failure);
        if (previous == null ? text == null : previous.Settings == settings && previous.Message == text) return;
        Volatile.Write(ref failure, text == null ? null : new RenderError(settings, text));
        control.Changed.Set();
    }

    private void RenderSchedule(OverlayControl.Settings settings, FramePlan plan, DirtyJpeg dirty,
        ClockPainter fallback, HardwareSampler sensors, int intervalSeconds)
    {
        ThemeDesign design=settings.Design;
        bool clockVisible = design==null ? (settings.Options & OverlayControl.Time) != 0 : design.HasClock;
        bool dateVisible=design!=null && design.HasDate;
        long step=design!=null && design.Seconds?Second:Minute;
        long interval = intervalSeconds * Second;
        int sampleOptions = (settings.Options & ~OverlayControl.IntervalMask) | OverlayControl.IntervalOption(intervalSeconds);
        long nextSample = sensors == null ? long.MaxValue : 0;
        Generation previous = active;
        HardwareReading reading = HardwareReading.Unavailable;
        while (!Interrupted(settings))
        {
            long start = Stopwatch.GetTimestamp();
            long now = DateTime.UtcNow.Ticks;
            if (now >= nextSample)
            {
                if (nextSample != 0 && now - nextSample >= interval)
                    TransferMetrics.Log.DirtySkipped((int)((now - nextSample) / interval));
#if OVERLAY_BENCHMARK
                reading = (sampleOptions&(WindowsReading.Flag|GpuPerformanceReading.SchedulerFlag))!=0?sensors.Sample(sampleOptions,design):
                    OverlayBenchmark.Sample(sensors, sampleOptions);
#else
                reading = sensors.Sample(sampleOptions,design);
#endif
                if (dirty != null)
                    Report(settings, sensors.UnsupportedGpuTemperature ? "GPU-Temperatur für diesen Adapter nicht verfügbar." : null);
                TransferMetrics.Log.SensorSample(TransferMetrics.Micros(Stopwatch.GetTimestamp() - start),
                    reading.CpuLoad, reading.GpuLoad, reading.GpuTemperature);
                nextSample = now - now % interval + interval;
                now = DateTime.UtcNow.Ticks;
            }
            if (Interrupted(settings)) return;
            long minute = clockVisible ? now-now%step : dateVisible ? new DateTime(now,DateTimeKind.Utc).ToLocalTime().Date.Ticks : 0;
            if (previous == null || previous.Settings != settings || previous.UtcMinute != minute ||
                !reading.Equals(previous.Reading))
            {
                DateTime local = clockVisible || dateVisible ? new DateTime(now, DateTimeKind.Utc).ToLocalTime() : DateTime.MinValue;
#if PHASE65_BENCHMARK
                if (clockVisible && OverlayBenchmark.FixedClock) local = new DateTime(2026, 11, 28, 12, 34, 0);
#endif
#if PHASE66_BENCHMARK
                if (clockVisible && OverlayBenchmark.StressClock) local = OverlayBenchmark.ChangedClock();
#endif
                bool changed = dirty != null ? dirty.Begin(local, settings.Options, reading, budget-first.Bytes-second.Bytes) :
                    fallback.Update(local, settings.Options, reading, settings.Layout, design);
                if (!changed && previous != null && (dirty != null ||
                    (previous.Settings.Appearance == settings.Appearance && previous.UtcMinute == minute &&
                        previous.Reading.Equals(reading))))
                {
                    bool appearanceChanged = previous.Settings.Appearance != settings.Appearance;
                    lock (gate) SetReading(previous, settings, minute, reading);
                    if (appearanceChanged) control.Changed.Set();
                }
                else
                {
                    Generation next = Writable(settings);
                    if (next == null)
                    {
                        if (dirty != null) dirty.Abort();
                        return;
                    }
                    if (!Build(settings, plan, dirty, fallback, next)) return;
                    if (Interrupted(settings) || (design==null && clockVisible && UtcMinute(DateTime.UtcNow.Ticks)!=minute))
                    {
                        if (dirty != null) dirty.Abort();
                        TransferMetrics.Log.DirtySkipped(1);
                        continue;
                    }
                    SetReading(next, settings, minute, reading);
                    if (!Publish(next))
                    {
                        if (dirty != null) dirty.Abort();
                        TransferMetrics.Log.DirtySkipped(1);
                        continue;
                    }
                    TransferMetrics.Log.DirtyLatency(TransferMetrics.Micros(Stopwatch.GetTimestamp() - start));
                    previous = next;
                }
                if (dirty != null && reclaim && previous != null)
                {
                    Generation retired = Writable(settings);
                    if (retired == null) return;
                    dirty.TrimPatches(retired.Frames, previous.Frames);
                    retired.Settings = null;
                    reclaim = false;
                }
            }
            long nextMinute = clockVisible ? minute + step : dateVisible ? NextDateChange(now) : long.MaxValue;
            if (!WaitUntil(Math.Min(nextSample, nextMinute), settings)) return;
        }
    }

    private static long NextDateChange(long now)
    {
        DateTime midnight=new DateTime(now,DateTimeKind.Utc).ToLocalTime().Date.AddDays(1);
        while(TimeZoneInfo.Local.IsInvalidTime(midnight)) midnight=midnight.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(midnight).Ticks;
    }

    private static void SetReading(Generation slot, OverlayControl.Settings settings, long minute, HardwareReading reading)
    {
        slot.Settings = settings;
        slot.UtcMinute = minute;
        slot.Reading = reading;
    }

    private bool Build(OverlayControl.Settings settings, FramePlan plan, DirtyJpeg dirty, ClockPainter fallback, Generation target)
    {
        if (dirty == null) target.ClearFrames();
        int rendered = 0;
        int previousPayload = 0, nextPayload = 0;
        Generation previous = active;
        Generation other = target == first ? second : first;
        PreparedFrame[] frames = target.Frames;
        long started = Stopwatch.GetTimestamp();
        TransferMetrics.Log.OverlayBuildStart(false);
        bool complete = false;
        try
        {
            for (int i = 0; i < plan.Unique.Length; i++)
            {
                if (Interrupted(settings)) return false;
                int index = plan.Unique[i];
                long frameStart = Stopwatch.GetTimestamp();
                int free = budget - first.Bytes - second.Bytes;
                if (dirty != null)
                {
                    if (frames[index] == null)
                    {
                        frames[index] = new PreparedFrame();
                        target.Bytes += 48;
                        free -= 48;
                    }
                    PreparedFrame source = previous == null ? null : previous.Frames[index];
                    target.Bytes += dirty.BuildFrame(index, frames[index], source, other.Frames[index], free);
                    if (source != null && source.Virtual != null) previousPayload += source.Virtual.PatchBytes;
                    nextPayload += frames[index].Virtual.PatchBytes;
                }
                else
                {
                    PreparedFrame frame = fallback.Combine(media.Frames[index]);
                    int bytes = DirtyJpeg.PacketAllocation(frame.Bytes - 64);
                    if (bytes > free)
                        throw new InvalidOperationException("Die GDI+-Overlay-Generationen passen nicht in das Arbeitsbudget.");
                    frames[index] = frame;
                    target.Bytes += bytes;
                }
                rendered++;
                TransferMetrics.Log.OverlayFrame(TransferMetrics.Micros(Stopwatch.GetTimestamp() - frameStart) / 1000,
                    resident + first.Bytes + second.Bytes + (dirty == null ? 0 : dirty.CacheBytes));
            }
            for (int i = 0; i < frames.Length; i++)
                if (plan.Canonical[i] >= 0) frames[i] = frames[plan.Canonical[i]];
            complete = true;
            return true;
        }
        finally
        {
            if (!complete && dirty != null) dirty.Abort();
            TransferMetrics.Log.OverlayBuildStop(TransferMetrics.Micros(Stopwatch.GetTimestamp() - started) / 1000,
                rendered, resident + first.Bytes + second.Bytes + (dirty == null ? 0 : dirty.CacheBytes), complete);
            if (dirty != null)
            {
                TransferMetrics.Log.DirtyIntervals(dirty.LayerDraws, dirty.LastTileEncodes,
                    dirty.LastReusedBytes, dirty.LastEncodedBytes);
                TransferMetrics.Log.OverlayBuffers(0, 0, dirty.LastPatchAllocations,
                    dirty.CacheBytes + first.Bytes + second.Bytes + resident + DirtyJpeg.ScratchAllowance);
                TransferMetrics.Log.SegmentMemory(dirty.RestartBytes, dirty.BgrBytes,
                    dirty.MetadataBytes + first.Bytes + second.Bytes, dirty.PatchCapacityBytes,
                    previousPayload, nextPayload);
                TransferMetrics.Log.SegmentEncoding(TransferMetrics.Micros(dirty.LastEncodeTicks));
#if PHASE65_BENCHMARK
                OverlayBenchmark.RecordTiles(dirty.LastTileEncodes, dirty.LastDecodeTicks);
#endif
#if PHASE66_BENCHMARK
                OverlayBenchmark.RecordRegions(dirty.LastRegionDecodes, dirty.LastRegionTicks);
#endif
            }
        }
    }


    private bool WaitUntil(long ticks, OverlayControl.Settings settings)
    {
        while (!Interrupted(settings))
        {
            if(ticks==long.MaxValue)
            {
                if(WaitHandle.WaitAny(signals)==0)return false;
                continue;
            }
            long remaining = ticks - DateTime.UtcNow.Ticks;
            if (remaining <= 0) return true;
            int milliseconds = (int)Math.Min(Int32.MaxValue,(remaining + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
            if (WaitHandle.WaitAny(signals, milliseconds) == 0) break;
        }
        return false;
    }

    private bool Publish(Generation generation)
    {
        lock (gate)
        {
            if (Interrupted(generation.Settings)) return false;
            active = generation;
        }
        TransferMetrics.Log.OverlayMinute();
        TransferMetrics.Log.OverlayPublished(media.Bytes + generation.Bytes);
        control.Changed.Set();
        return true;
    }

    public void Dispose()
    {
        lock (gate)
        {
            Volatile.Write(ref disposed, true);
            wake.Set();
        }
        thread.Join();
        lock (gate)
        {
            active = null;
            first.ClearFrames();
            second.ClearFrames();
        }
        wake.Dispose();
    }

    private sealed class FramePlan
    {
        internal readonly int[] Canonical, Unique;
        internal FramePlan(PreparedMedia media, int fps)
        {
            Canonical = new int[media.Count];
            var unique = new List<int>();
            var known = new Dictionary<PreparedFrame, int>(new FrameEquality());
            long start = 0;
            bool native = Playback.UsesSourceTimeline(fps);
            long stride = native ? 0 : Playback.GridStride(media.Ends[media.Count - 1], fps);
            for (int i = 0; i < media.Count; i++)
            {
                Canonical[i] = -1;
                long end = media.Ends[i];
                if (native || media.Count == 1 || (start * fps + stride - 1) / stride * stride < (long)end * fps)
                {
                    int id;
                    if (!known.TryGetValue(media.Frames[i], out id))
                    {
                        id = i;
                        known.Add(media.Frames[i], id);
                        unique.Add(id);
                    }
                    Canonical[i] = id;
                }
                start = end;
            }
            Unique = unique.ToArray();
        }
    }

    private sealed class FrameEquality : IEqualityComparer<PreparedFrame>
    {
        public bool Equals(PreparedFrame left, PreparedFrame right) { return left.SameAs(right); }
        public int GetHashCode(PreparedFrame frame) { return frame.Bytes; }
    }
}
