using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Threading;

internal sealed class PreparedFrame
{
    internal const int BlockSize = 16 * 1024;
    private static readonly byte[][] NoBlocks = new byte[0][];
    internal byte[][] Chunks { get; private set; }
    internal int Bytes { get; private set; }
    internal SegmentedJpeg Virtual { get; private set; }
    internal int DataBlocks { get { return (Bytes + BlockSize - 1) / BlockSize; } }
    internal bool NeedsDelimiter { get { return Bytes % 512 == 0; } }

    // Writable frames belong only to an unpublished overlay slot.
    internal PreparedFrame() { Chunks = NoBlocks; }

    internal PreparedFrame(byte[][] chunks)
    {
        Chunks = chunks;
        foreach (byte[] chunk in chunks)
            Bytes += chunk.Length;
    }

    internal void Bind(SegmentedJpeg frame)
    {
        Virtual = frame;
        Bytes = frame.Length + 64;
    }

    internal int BlockLength(int index) { return Math.Min(BlockSize, Bytes - index * BlockSize); }

    internal int ResidentBytes
    {
        get { return BaseQuality == 0 ? DirtyJpeg.PacketAllocation(Bytes - 64) : Virtual.ResidentBytes+48; }
    }

    internal int BaseQuality { get; private set; }

    internal static PreparedFrame Canonical(byte[] jpeg, int[] starts, int quality)
    {
        var frame = new PreparedFrame { BaseQuality = quality };
        frame.Bind(new SegmentedJpeg(jpeg, starts, false));
        return frame;
    }

    internal int Reserve(int bytes, int free, out int newBlocks)
    {
        int needed = (bytes + BlockSize - 1) / BlockSize;
        newBlocks = Math.Max(0, needed - Chunks.Length);
        int growth = newBlocks * (BlockSize + 32 + IntPtr.Size) + (Chunks.Length == 0 ? 32 : 0);
        if (growth > free)
            throw new InvalidOperationException("Die USB-Puffer passen nicht in das 96-MiB-Arbeitsbudget.");
        if (newBlocks != 0)
        {
            var blocks = new byte[needed][];
            Array.Copy(Chunks, blocks, Chunks.Length);
            for (int i = Chunks.Length; i < needed; i++)
                blocks[i] = new byte[BlockSize];
            Chunks = blocks;
        }
        Bytes = bytes;
        return growth;
    }

    internal bool SameAs(PreparedFrame other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other == null || Bytes != other.Bytes) return false;
        if (Virtual != null || other.Virtual != null)
        {
            if (Virtual != null && other.Virtual != null) return Virtual.SameAs(other.Virtual);
            PreparedFrame packed = Virtual == null ? this : other;
            var reader = new SegmentedJpeg.Reader(Virtual ?? other.Virtual);
            for (int i = 0; i < packed.DataBlocks; i++)
            {
                int offset = i == 0 ? 64 : 0;
                if (!reader.Match(packed.Chunks[i], offset, packed.BlockLength(i) - offset)) return false;
            }
            return true;
        }
        int blocks = DataBlocks;
        for (int i = 0; i < blocks; i++)
        {
            byte[] left = Chunks[i], right = other.Chunks[i];
            int length = BlockLength(i);
            for (int j = 0; j < length; j++)
                if (left[j] != right[j]) return false;
        }
        return true;
    }
}

internal sealed class PreparedMedia
{
    internal const int MaxGifBytes = 25 * 1024 * 1024;
    internal const int MaxFrames = 1000;
    internal const int MaxPreparedBytes = 64 * 1024 * 1024;
    internal const int MaxCanvasPixels = 4 * 1024 * 1024;
    internal const int DefaultFps = 0; // Stored value for the GIF's own timeline.
    internal readonly bool Animated;
    internal readonly PreparedFrame[] Frames;
    internal readonly int[] Ends;
    internal readonly int Count;
    internal readonly int Bytes;
    internal readonly int Duration;
    internal readonly int SourceFrames;
    internal readonly string SourceName, SourceType;
    internal readonly bool? Cropped;

    internal PreparedMedia(bool animated, PreparedFrame[] frames, int[] ends, int count, int bytes,
        int sourceFrames = 0, string sourceName = null, string sourceType = null, bool? cropped = null, int duration = 0)
    {
        Animated = animated;
        Frames = frames;
        Ends = ends;
        Count = count;
        Bytes = bytes;
        Duration = ends == null ? duration : ends[count - 1];
        SourceFrames = sourceFrames;
        SourceName = sourceName;
        SourceType = sourceType;
        Cropped = cropped;
    }

    internal PreparedMedia WithoutFrames(bool includeStill=false)
    {
        return (Animated || includeStill) && Frames != null ? new PreparedMedia(Animated, null, null, Count, Bytes,
            SourceFrames, SourceName, SourceType, Cropped, Duration) : this;
    }

    internal static PreparedMedia Still(byte[] jpeg)
    {
        var frame = new PreparedFrame(Display.BuildFrame(jpeg));
        return new PreparedMedia(false, new[] { frame }, new[] { 0 }, 1, frame.Bytes);
    }
}

internal static class Playback
{
    internal const int NativeMaxFps = 30;
    internal static bool UsesSourceTimeline(int fps) { return fps == PreparedMedia.DefaultFps || fps == 30; }

    internal static void Run(PreparedMedia media, int fps, CancellationToken stop,
        Action<PreparedFrame, long, bool> send, Action onFirstFrame, OverlayControl control = null, Action<string> report = null,
        Action<OverlayRenderer.FrameLease> preview = null)
    {
        using (var overlay = new OverlayPlayback(media, fps, stop, control, report))
            RunTimeline(media, fps, stop, send, onFirstFrame, overlay, preview);
    }

    private static void RunTimeline(PreparedMedia media, int fps, CancellationToken stop,
        Action<PreparedFrame, long, bool> send, Action onFirstFrame, OverlayPlayback overlay, Action<OverlayRenderer.FrameLease> preview)
    {
        var clock = Stopwatch.StartNew();
        OverlayRenderer.FrameLease last = default(OverlayRenderer.FrameLease);
        try
        {
            RunWithLast(media, fps, stop, send, onFirstFrame, overlay, clock, ref last, preview);
        }
        finally { last.Release(); }
    }

    private static void RunWithLast(PreparedMedia media, int fps, CancellationToken stop,
        Action<PreparedFrame, long, bool> send, Action onFirstFrame, OverlayPlayback overlay,
        Stopwatch clock, ref OverlayRenderer.FrameLease last, Action<OverlayRenderer.FrameLease> preview)
    {
        long started = 0;
        if (media.Frames.Length == 1)
        {
            long next = 0;
            while (!stop.IsCancellationRequested)
            {
                if (SendFrame(overlay.Select(0), ref last, true, clock.ElapsedMilliseconds >= next,
                    0, send, onFirstFrame, preview, ref started))
                {
                    next = clock.ElapsedMilliseconds + Display.RefreshIntervalMs;
                }
                long delay = next - clock.ElapsedMilliseconds;
                if (delay > 0 && overlay.Wait((int)delay)) return;
            }
            return;
        }
        if (UsesSourceTimeline(fps))
        {
            RunNative(media, fps == PreparedMedia.DefaultFps ? NativeMaxFps : fps,
                stop, send, onFirstFrame, overlay, ref last, preview);
            return;
        }

        long frequency = Stopwatch.Frequency;
        long epoch = Stopwatch.GetTimestamp();
        long nextSlot = 0, earliestSlot = 0, skipped = 0, keepalive = 0;
        int period = media.Ends[media.Count - 1];
        using (var timer = overlay.CreateTimer())
        {
            while (!stop.IsCancellationRequested)
            {
                long due = epoch + Deadline(nextSlot, frequency, fps);
                long now = Stopwatch.GetTimestamp();
                if (now < due)
                {
                    bool changed;
                    bool stopped = timer.WaitUntil(due, out changed);
#if PHASE801_BENCHMARK
                    TimingProbe.Woke(stopped, changed);
#endif
#if PHASE65_BENCHMARK
                    OverlayBenchmark.RecordWait(Stopwatch.GetTimestamp() - now);
#endif
                    if (stopped) return;
                    if (changed)
                    {
                        long current = (Stopwatch.GetTimestamp() - epoch) * fps / frequency;
                        nextSlot = Math.Min(nextSlot, Math.Max(earliestSlot, current));
                    }
                    continue;
                }
                long slot = (now - epoch) * fps / frequency;
                skipped += slot - nextSlot;
#if PHASE65_BENCHMARK
                OverlayBenchmark.RecordMissed(slot - nextSlot);
                OverlayBenchmark.RecordIdentical(nextSlot - earliestSlot);
#endif
                nextSlot = earliestSlot = slot + 1;
                long nominal = epoch + Deadline(slot, frequency, fps);
                // A wake close to the next slot would otherwise cause a burst.
                if (now - nominal > frequency / (2 * fps))
                {
                    skipped++;
#if PHASE65_BENCHMARK
                    OverlayBenchmark.RecordMissed(1);
#endif
                    continue;
                }
                long elapsed = slot * 1000 / fps;
                int index = FrameAt(media, elapsed);
                var candidate = overlay.Select(index);
#if PHASE801_BENCHMARK
                TimingProbe.Selected(nominal, now, elapsed, index);
#endif
#if PHASE65_BENCHMARK
                OverlayBenchmark.RecordSlot(nominal, now, Stopwatch.GetTimestamp() - now, elapsed);
#endif
                if (SendFrame(candidate, ref last, true, now >= keepalive,
                    skipped, send, onFirstFrame, preview, ref started))
                {
                    keepalive = Stopwatch.GetTimestamp() + Display.RefreshIntervalMs * frequency / 1000;
                    skipped = 0;
                }
                // Within the same source frame even the selection is redundant.
                // Overlay publications can bring the wake forward independently.
                long sourceBoundary = elapsed - elapsed % period + media.Ends[index];
                long sourceSlot = (sourceBoundary * fps + 999) / 1000;
                long refreshSlot = ((keepalive - epoch) * fps + frequency - 1) / frequency;
                long following = Math.Max(nextSlot, Math.Min(sourceSlot, refreshSlot));
#if PHASE801_BENCHMARK
                TimingProbe.GridBypassed(following - nextSlot);
#endif
                nextSlot = following;
            }
        }
    }

    private static void RunNative(PreparedMedia media, int limit, CancellationToken stop, Action<PreparedFrame, long, bool> send,
        Action onFirstFrame, OverlayPlayback overlay, ref OverlayRenderer.FrameLease last,
        Action<OverlayRenderer.FrameLease> preview)
    {
        long frequency = Stopwatch.Frequency;
        long epoch = Stopwatch.GetTimestamp();
#if PHASE801_BENCHMARK
        limit = TimingProbe.NativeLimit;
#endif
        long spacing = Deadline(1, frequency, limit);
        long allowed = epoch, boundary = epoch, keepalive = epoch, started = 0;
        long lastOrdinal = -1, skipped = 0;
        bool changed = false;
        using (var timer = overlay.CreateTimer())
        {
            while (!stop.IsCancellationRequested)
            {
                long due = changed ? allowed : Math.Max(allowed, Math.Min(boundary, keepalive));
                long now = Stopwatch.GetTimestamp();
                if (now < due)
                {
                    bool signaled;
                    bool stopped = timer.WaitUntil(due, out signaled);
#if PHASE801_BENCHMARK
                    TimingProbe.Woke(stopped, signaled);
#endif
                    if (stopped) return;
                    changed |= signaled;
                    continue;
                }

                long elapsed = (now - epoch) * 1000 / frequency;
                int index = FrameAt(media, elapsed);
                long loop = elapsed / media.Duration;
                long ordinal = loop * media.Count + index;
                long end = loop * media.Duration + media.Ends[index];
                boundary = epoch + Deadline(end, frequency, 1000);
                // The deadline chooses the current source frame. The link gate
                // only controls transfer starts and never moves the GIF epoch.
                var candidate = overlay.Select(index);
                if (Stopwatch.GetTimestamp() >= boundary)
                {
                    candidate.Release();
                    changed = true;
                    continue;
                }
                skipped += Math.Max(0, ordinal - lastOrdinal - 1);
                lastOrdinal = ordinal;
#if PHASE801_BENCHMARK
                long sourceStart = loop * media.Duration + (index == 0 ? 0 : media.Ends[index - 1]);
                TimingProbe.Selected(epoch + Deadline(sourceStart, frequency, 1000), now, elapsed, index);
#endif
                if (SendFrame(candidate, ref last, true, now >= keepalive,
                    skipped, send, onFirstFrame, preview, ref started, trackStart: true))
                {
                    allowed = started + spacing;
                    keepalive = Stopwatch.GetTimestamp() + Display.RefreshIntervalMs * frequency / 1000;
                    skipped = 0;
                }
                changed = false;
            }
        }
    }

    internal static long Deadline(long frame, long frequency, int fps) { return (frame * frequency + fps - 1) / fps; }

    // The rational grid continues across loops. The phases reachable within the
    // GIF period form a lattice with this stride, in units of milliseconds × FPS.
    internal static long GridStride(int duration, int fps)
    {
        long first = (long)duration * fps, second = 1000;
        while (second != 0)
        {
            long rest = first % second;
            first = second;
            second = rest;
        }
        return first;
    }


    private static bool SendFrame(OverlayRenderer.FrameLease candidate, ref OverlayRenderer.FrameLease last,
        bool due, bool refresh, long skipped, Action<PreparedFrame, long, bool> send, Action onFirstFrame,
        Action<OverlayRenderer.FrameLease> preview, ref long started, bool trackStart = false)
    {
        try
        {
            bool first = last.Frame == null;
#if PHASE65_BENCHMARK
            long beforeCompare = Stopwatch.GetTimestamp();
#endif
            bool changed = !candidate.Frame.SameAs(last.Frame);
            bool sent = due && (changed || refresh);
#if PHASE65_BENCHMARK
            OverlayBenchmark.RecordComparison(Stopwatch.GetTimestamp() - beforeCompare, changed, sent);
#endif
            if (sent)
            {
                if (trackStart) started = Stopwatch.GetTimestamp();
                send(candidate.Frame, skipped, changed);
                if (preview != null) preview(candidate);
            }
            // Equal content is interchangeable for the next comparison. Move the
            // retained lease even when nothing was sent, so a retired slot can drain.
            if (sent || !changed)
            {
                last.Release();
                last = candidate;
                candidate = default(OverlayRenderer.FrameLease);
            }
            if (sent && first) onFirstFrame();
            return sent;
        }
        finally { candidate.Release(); }
    }

    internal static int FrameAt(PreparedMedia media, long elapsed)
    {
        if (media.Count == 1) return 0;
        int position = (int)(elapsed % media.Ends[media.Count - 1]);
        int index = Array.BinarySearch(media.Ends, position + 1);
        return index < 0 ? ~index : index;
    }

    private sealed class OverlayPlayback : IDisposable
    {
        private readonly PreparedMedia media;
        private readonly int fps;
        private readonly CancellationToken stop;
        private readonly OverlayControl control;
        private readonly Action<string> report;
        private readonly WaitHandle[] signals;
        private OverlayRenderer renderer;
        private OverlayControl.Settings settings;
        private string reported;

        internal OverlayPlayback(PreparedMedia media, int fps, CancellationToken stop, OverlayControl control, Action<string> report)
        {
            this.media = media;
            this.fps = fps;
            this.stop = stop;
            this.control = control;
            this.report = report;
            if (control != null) signals = new WaitHandle[] { stop.WaitHandle, control.Changed };
        }

        internal OverlayRenderer.FrameLease Select(int index)
        {
            if (control == null) return new OverlayRenderer.FrameLease(media.Frames[index]);
            OverlayControl.Settings next = control.Current;
            if ((next.Options & OverlayControl.Visible) == 0)
            {
                if (renderer != null)
                {
                    Dispose();
                    if (reported != null && report != null) report("");
                    reported = null;
                }
                return new OverlayRenderer.FrameLease(media.Frames[index]);
            }
            if (renderer == null)
                renderer = new OverlayRenderer(media, fps, control, stop);
            if (settings != next)
            {
                settings = next;
                renderer.Refresh();
            }
            string status = renderer.Failure(next);
            if (status != reported)
            {
                if (report != null) report(status ?? "");
                reported = status;
            }
            return renderer.Select(index, next);
        }

        internal bool Wait(int milliseconds)
        {
            return signals == null ? stop.WaitHandle.WaitOne(milliseconds) : WaitHandle.WaitAny(signals, milliseconds) == 0;
        }

        internal FrameTimer CreateTimer() { return new FrameTimer(stop.WaitHandle, control == null ? null : control.Changed, true); }

        public void Dispose()
        {
            if (renderer == null) return;
            renderer.Dispose();
            renderer = null;
        }
    }
}

[EventSource(Name = "TRCC-Mini-Playback")]
internal sealed class TransferMetrics : EventSource
{
    internal static readonly TransferMetrics Log = new TransferMetrics();

    [Event(1, Level = EventLevel.Informational)]
    public void FrameWritten(int bytes, long skipped, bool changed)
    {
        if (IsEnabled())
            WriteEvent(1, bytes, skipped, changed);
    }

    [Event(2, Level = EventLevel.Informational)]
    public void OverlayMinute()
    {
        if (IsEnabled()) WriteEvent(2);
    }

    [Event(3, Level = EventLevel.Verbose)]
    public void OverlayFrame(int milliseconds, int preparedBytes)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None)) WriteEvent(3, milliseconds, preparedBytes);
    }

    [Event(4, Level = EventLevel.Informational)]
    public void OverlayBuildStart(bool scheduled)
    {
        if (IsEnabled()) WriteEvent(4, scheduled);
    }

    [Event(5, Level = EventLevel.Informational)]
    public void OverlayBuildStop(int milliseconds, int frames, int preparedBytes, bool complete)
    {
        if (IsEnabled()) WriteEvent(5, milliseconds, frames, preparedBytes, complete);
    }

    [Event(6, Level = EventLevel.Informational)]
    public void OverlayPublished(int preparedBytes)
    {
        if (IsEnabled()) WriteEvent(6, preparedBytes);
    }

    [NonEvent]
    internal static int Micros(long ticks) { return (int)(ticks * 1000000L / Stopwatch.Frequency); }

    [Event(7, Level = EventLevel.Informational)]
    public void SensorSample(int microseconds, int cpu, int gpu, int temperature)
    {
        if (IsEnabled()) WriteEvent(7, microseconds, cpu, gpu, temperature);
    }

    [Event(8, Level = EventLevel.Informational)]
    public void OverlayCosts(int composeMicroseconds, int jpegMicroseconds)
    {
        if (IsEnabled()) WriteEvent(8, composeMicroseconds, jpegMicroseconds);
    }

    [Event(9, Level = EventLevel.Informational)]
    public void UsbCost(int microseconds)
    {
        if (IsEnabled()) WriteEvent(9, microseconds);
    }

    [Event(10, Level = EventLevel.Informational)]
    public void DirtyPrepared(int microseconds, int fullFrames, int cacheBytes)
    {
        if (IsEnabled()) WriteEvent(10, microseconds, fullFrames, cacheBytes);
    }

    [Event(11, Level = EventLevel.Informational)]
    public void DirtyIntervals(int layers, int intervals, long reusedBytes, long encodedBytes)
    {
        if (IsEnabled()) WriteEvent(11, layers, intervals, reusedBytes, encodedBytes);
    }

    [Event(12, Level = EventLevel.Informational)]
    public void DirtyLatency(int microseconds)
    {
        if (IsEnabled()) WriteEvent(12, microseconds);
    }

    [Event(13, Level = EventLevel.Informational)]
    public void DirtySkipped(int count)
    {
        if (IsEnabled()) WriteEvent(13, count);
    }

    [Event(14, Level = EventLevel.Informational)]
    public void OverlayBuffers(int newBlocks, int blocksUsed, int arenaAllocations, int liveBytes)
    {
        if (IsEnabled()) WriteEvent(14, newBlocks, blocksUsed, arenaAllocations, liveBytes);
    }

    [Event(15, Level = EventLevel.Informational)]
    public void SegmentMemory(int restart, int bgr, int metadata, int patchStorage, int previous, int candidate)
    {
        if (IsEnabled()) WriteEvent(15, restart, bgr, metadata, patchStorage, previous, candidate);
    }

    [Event(16, Level = EventLevel.Informational)]
    public void SegmentAssembly(int microseconds)
    {
        if (IsEnabled()) WriteEvent(16, microseconds);
    }

    [Event(17, Level = EventLevel.Informational)]
    public void SegmentEncoding(int microseconds)
    {
        if (IsEnabled()) WriteEvent(17, microseconds);
    }
}
