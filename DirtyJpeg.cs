using System;
using System.Diagnostics;
using System.Drawing;
using System.Collections.Generic;

internal sealed class OverlayMemoryPlan
{
    private readonly bool[] covered;
    private readonly bool[] changing;
    internal readonly int SceneBytes;
    internal const int FrameMetadata=192;
    internal const int PacketMetadata=192;
    internal const int PatchSlotBytes=80;

    internal OverlayMemoryPlan(OverlayControl.Settings settings)
    {
        if(settings==null || (settings.Options&OverlayControl.Visible)==0)return;
        covered=new bool[DirtyJpeg.Tiles];
        changing=new bool[DirtyJpeg.Tiles];
        var design=settings.Design;
        if(design==null)
        {
            using(var layers=new OverlayLayers())
                for(int i=0;i<covered.Length;i++)
                    changing[i]=covered[i]=layers.CoversPossibleTile(DirtyJpeg.TileBounds(i),settings.Options,settings.Layout);
            return;
        }
        int sprites=0,mask=0;
        for(int i=0;i<design.Elements.Length;i++)
        {
            if(!design.OnScreen[i])continue;
            var e=design.Elements[i];
            var area=ThemeScene.BudgetArea(e);
            if(area.IsEmpty)continue;
            sprites+=area.Width*area.Height*4+(e.Asset==null?0:e.Asset.Width*e.Asset.Height*4);
            if(e.HasShadow)mask=Math.Max(mask,area.Width*area.Height*3);
            var wire=ThemeScene.Wire(area);
            for(int tile=0;tile<covered.Length;tile++)
                if(wire.IntersectsWith(DirtyJpeg.TileBounds(tile)))
                {
                    covered[tile]=true;
                    if(e.Kind<=ElementKind.Sensor)changing[tile]=true;
                }
        }
        SceneBytes=Math.Min(ThemeScene.ResourceLimit,sprites+mask)+design.AssetBytes;
    }

    internal int FrameBytes(PreparedFrame frame)
    {
        if(covered==null)return 0;
        // Static overlay intervals are shared by both generations. Reserve a
        // second buffer where a sensor, date or time can change the pixels.
        int bytes=FrameMetadata+2*(PacketMetadata+IntPtr.Size);
        if(frame.BaseQuality==0)bytes+=frame.ResidentBytes;
        int average=(frame.Bytes-64)/DirtyJpeg.Tiles;
        for(int tile=0;tile<covered.Length;tile++)
        {
            if(!covered[tile])continue;
            int original=frame.BaseQuality==0?average:frame.Virtual.Original(tile).Length;
            bytes+=2*16+PatchSlotBytes+(changing[tile]?2:1)*(32+DirtyJpeg.PatchCapacity(original+64));
        }
        return bytes;
    }
}

internal sealed class DirtyJpeg : IDisposable
{
    internal const int MaxWorkingBytes = 96 * 1024 * 1024;
    internal const int ScratchAllowance = 12 * 1024 * 1024;
    private const int Columns = (TurboJpeg.Width + TurboJpeg.TileWidth - 1) / TurboJpeg.TileWidth;
    internal const int Tiles = Columns * (TurboJpeg.Height / TurboJpeg.TileHeight);
    private const int Horizontal = 1, PackedHorizontal = 2, PackedVertical = 3;
    private readonly TurboJpeg codec;
    private readonly OverlayLayers layers;
    private readonly Rectangle[] bounds = new Rectangle[Tiles];
    private readonly bool[] hot = new bool[Tiles];
    private PatchLayout hotLayout;
    private readonly bool[] coldNeeded = new bool[Tiles];
    private readonly RegionalJpeg regions;
    private readonly bool[] dirty = new bool[Tiles];
    private readonly bool[] retry = new bool[Tiles];
    private readonly int[] pending = new int[Tiles];
    private readonly bool[] covered = new bool[Tiles];
    private PatchLayout patchLayout;
    private readonly byte[] composite = new byte[TurboJpeg.TileWidth * TurboJpeg.TileHeight * 3];
    private readonly byte[] residual = new byte[TurboJpeg.TileWidth * TurboJpeg.TileHeight * 3];
    private readonly byte[] encodedTile = new byte[TurboJpeg.TileWidth * TurboJpeg.TileHeight * 3 + 64];
    private readonly int cacheMode;
    private const int TileEntryBytes = 144;
    private int TileReferencesBytes { get { return hotLayout.Tiles.Length * 8 + 32; } }
    private int bgrLimit = MaxWorkingBytes;
    private int sceneReserve;
    private Dictionary<BgrKey, BgrTile> bgr = new Dictionary<BgrKey, BgrTile>();
    private int evictionIndex;
    private int geometry = Int32.MinValue;
    private OverlayLayout styles;
    private ThemeDesign design;
    private ThemeScene scene;
    private bool legacyDrawn;
    private readonly TileCodec tiles = new TileCodec();
    private readonly Action<Rectangle> invalidate;
    private readonly Background[] frames;
    private int pendingCount;
    internal int RestartBytes { get; private set; }
    internal int BgrBytes { get; private set; }
    internal int MetadataBytes { get; private set; }
    internal int PatchCapacityBytes { get; private set; }
    internal int CacheBytes { get { return RestartBytes + BgrBytes + MetadataBytes + PatchCapacityBytes +
        (scene==null?0:scene.Bytes) + (design==null?0:design.AssetBytes); } }
    internal int LayerDraws { get; private set; }
    internal int LastTileEncodes { get; private set; }
    internal long LastReusedBytes { get; private set; }
    internal long LastEncodedBytes { get; private set; }
    internal int LastPatchAllocations { get; private set; }
    internal long LastEncodeTicks { get; private set; }
    internal long LastDecodeTicks { get; private set; }
    internal long LastRegionTicks { get; private set; }
    internal int LastRegionDecodes { get; private set; }

    internal DirtyJpeg(int frames, int layout = -1, int cacheMode = 0, OverlayLayout styles = null, ThemeDesign design = null)
    {
        this.cacheMode = cacheMode;
        codec = new TurboJpeg();
        try
        {
            layers = new OverlayLayers();
            regions = new RegionalJpeg(codec);
            this.frames = new Background[frames];
            invalidate = Invalidate;
            for (int i = 0; i < Tiles; i++)
            {
                bounds[i]=TileBounds(i);
            }
            SetGeometry(layout, styles ?? OverlayLayout.Default, design);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static Rectangle TileBounds(int index)
    {
        int x=index%Columns*TurboJpeg.TileWidth,y=index/Columns*TurboJpeg.TileHeight;
        return new Rectangle(x,y,Math.Min(TurboJpeg.TileWidth,TurboJpeg.Width-x),TurboJpeg.TileHeight);
    }

    internal void LimitBgr(int bytes, int sceneBytes = 0)
    {
        bgrLimit = Math.Max(0,bytes);
        sceneReserve = Math.Min(ThemeScene.ResourceLimit, sceneBytes);
        if (BgrBytes > bgrLimit) DropBgr(BgrBytes-bgrLimit);
    }

    private void DropBgr(int bytes)
    {
        int initial = BgrBytes;
        int remaining = frames.Length;
        while (initial-BgrBytes < bytes && remaining-- != 0)
        {
            var frame = frames[evictionIndex];
            if (++evictionIndex == frames.Length) evictionIndex=0;
            ReleaseTiles(frame);
        }
        if (bgr.Count==0 && bgrSlots!=0)
        {
            bgr=new Dictionary<BgrKey,BgrTile>();
            BgrBytes-=bgrSlots*TileEntryBytes;
            bgrSlots=0;
        }
    }

    private void ReleaseTiles(Background frame)
    {
        if (frame == null || frame.Rgb == null) return;
        foreach (var tile in frame.Rgb)
        {
            if (tile == null || --tile.Readers != 0) continue;
            bgr.Remove(tile.Key);
            BgrBytes -= tile.Key.Data.Length + 32;
        }
        BgrBytes -= TileReferencesBytes;
        frame.Rgb=null;
    }

    internal bool SetGeometry(int options, OverlayLayout layout, ThemeDesign theme = null)
    {
        if (geometry == options && ReferenceEquals(styles, layout) && ReferenceEquals(design,theme)) return false;
        geometry = options;
        styles = layout;
        design = theme;
        for (int i = 0; i < Tiles; i++)
        {
            Rectangle tile = bounds[i];
            bool cache = theme!=null ? ThemeScene.Hot(tile,theme) :
                options < 0 ? layers.CoversTile(tile, true) : layers.CoversPossibleTile(tile, options, layout);
            hot[i] = theme!=null ? cache : cache && (cacheMode == 0 ||
                (cacheMode == 1 && layers.CoversPossibleTile(tile, options & OverlayControl.Hardware, layout)));
        }
        if (hotLayout == null || !hotLayout.Matches(hot))
        {
            if (BgrBytes != 0) DropBgr(BgrBytes);
            hotLayout = new PatchLayout(Tiles, hot);
        }
        return true;
    }

    internal static int PacketAllocation(int jpegBytes)
    {
        int wire = jpegBytes + 64;
        return wire + 128 + ((wire + 16383) / 16384 + 1) * 40;
    }

    internal void Prepare(int index, PreparedFrame source, int budget)
    {
        var frame = frames[index];
        bool canonical = source.BaseQuality != 0;
        if (frame == null)
        {
            int encoded = 0;
            if (!canonical)
            {
                codec.Decode(source);
                encoded = codec.EncodeBackground();
            }
            int metadata = OverlayMemoryPlan.FrameMetadata + (canonical ? 0 : (Tiles+1)*4);
            Require(encoded + metadata, budget);
            frame = new Background(source, encoded);
            if (!canonical)
            {
                Split(codec.Jpeg, encoded, frame.Basis.Starts);
                Buffer.BlockCopy(codec.Jpeg, 0, frame.Basis.Base, 0, encoded);
            }
            frames[index] = frame;
            RestartBytes += encoded;
            MetadataBytes += metadata;
        }

        int limit = Math.Min(bgrLimit, budget - (CacheBytes - BgrBytes));
        if (limit - BgrBytes < (frame.Rgb == null ? TileReferencesBytes : 0)) return;
        if (hotLayout.Tiles.Length == 0 || (frame.Rgb != null && Array.IndexOf(frame.Rgb, null) < 0)) return;
        // A full decode is cheaper for dense layouts. The same canonical JPEG
        // is used for regional misses during later generations.
        if (canonical) codec.Decode(source);
        else codec.DecodePixels(frame.Basis.Base, frame.Basis.Length, codec.Pixels, TurboJpeg.Width, TurboJpeg.Height);
        for (int slot = 0; slot < hotLayout.Tiles.Length; slot++)
        {
            if (frame.Rgb != null && frame.Rgb[slot] != null) continue;
            int i = hotLayout.Tiles[slot];
            Rectangle tile = bounds[i];
            int row = tile.Width * 3, bytes = row * tile.Height;
            for (int y = 0; y < tile.Height; y++)
                Buffer.BlockCopy(codec.Pixels, ((tile.Y + y) * TurboJpeg.Width + tile.X) * 3, composite, y * row, row);

            int mode = 0;
#if PHASE65_BENCHMARK
            int length = OverlayBenchmark.RawTiles ? bytes : tiles.Encode(composite, bytes, encodedTile);
#else
            int length = tiles.Encode(composite, bytes, encodedTile);
#endif
            byte[] winner = length == bytes ? composite : encodedTile;
#if PHASE65_BENCHMARK
            if (!OverlayBenchmark.RawTiles)
#endif
            if (length > 1)
            {
                Buffer.BlockCopy(winner, 0, tileCandidate, 0, length);
                winner = tileCandidate;
                TileCodec.Difference(composite, residual, row, tile.Height, false);
                int predicted = tiles.Encode(residual, bytes, encodedTile);
                KeepShorter(predicted, Horizontal, ref length, ref mode);
                int compact = TileCodec.PackResiduals(residual, bytes, encodedTile);
                KeepShorter(compact, PackedHorizontal, ref length, ref mode);
                TileCodec.Difference(composite, residual, row, tile.Height, true);
                compact = TileCodec.PackResiduals(residual, bytes, encodedTile);
                KeepShorter(compact, PackedVertical, ref length, ref mode);
            }
            var key = new BgrKey(new JpegSlice(winner, 0, length), mode);
            BgrTile cachedTile;
            bool exists = bgr.TryGetValue(key, out cachedTile);
            int growth = (frame.Rgb == null ? TileReferencesBytes : 0) +
                (exists ? 0 : length + 32 + (bgr.Count == bgrSlots ? TileEntryBytes : 0));
            if (growth > limit - BgrBytes) continue;
            if (!exists)
            {
                var data = new byte[length];
                Buffer.BlockCopy(winner, 0, data, 0, length);
                cachedTile = new BgrTile(new BgrKey(new JpegSlice(data, 0, length), mode, key.Hash));
                bgr.Add(cachedTile.Key, cachedTile);
                if (bgr.Count > bgrSlots) bgrSlots++;
            }
            if (frame.Rgb == null) frame.Rgb = new BgrTile[hotLayout.Tiles.Length];
            frame.Rgb[slot] = cachedTile;
            cachedTile.Readers++;
            BgrBytes += growth;
        }
    }

    private int bgrSlots;
    private readonly byte[] tileCandidate = new byte[TurboJpeg.TileWidth * TurboJpeg.TileHeight * 3];

    private void KeepShorter(int candidate, int mode, ref int length, ref int bestMode)
    {
        if (candidate >= length) return;
        Buffer.BlockCopy(encodedTile, 0, tileCandidate, 0, candidate);
        length = candidate;
        bestMode = mode;
    }

    private struct BgrKey : IEquatable<BgrKey>
    {
        internal readonly JpegSlice Data;
        internal readonly int Mode, Hash;
        internal BgrKey(JpegSlice data, int mode) : this(data,mode,data.ContentHash()) { }
        internal BgrKey(JpegSlice data, int mode, int hash) { Data=data; Mode=mode; Hash=hash; }
        public bool Equals(BgrKey other) { return Mode==other.Mode && Data.SameAs(other.Data); }
        public override bool Equals(object other) { return other is BgrKey && Equals((BgrKey)other); }
        public override int GetHashCode() { return Hash ^ Mode; }
    }

    private sealed class BgrTile
    {
        internal readonly BgrKey Key;
        internal int Readers;
        internal BgrTile(BgrKey key) { Key=key; }
    }

    private BgrTile CachedTile(Background frame, int tile)
    {
        int slot = hotLayout.Slots[tile];
        return frame.Rgb == null || slot < 0 ? null : frame.Rgb[slot];
    }
    internal bool Begin(DateTime now, int options, HardwareReading reading, int budget = int.MaxValue)
    {
        Array.Clear(dirty, 0, dirty.Length);
        Array.Clear(coldNeeded, 0, coldNeeded.Length);
        pendingCount = 0;
        if(design!=null)
        {
            if(legacyDrawn)
            {
                layers.Update(now,0,reading,invalidate,OverlayLayout.Default);
                legacyDrawn=false;
            }
            if(scene==null)scene=new ThemeScene(false);
            int available=budget-(CacheBytes-scene.Bytes);
            if(BgrBytes!=0 && available<sceneReserve)
            {
                DropBgr(sceneReserve-available);
                available=budget-(CacheBytes-scene.Bytes);
            }
            LayerDraws=scene.Update(design,now,reading,invalidate,available);
        }
        else
        {
            bool reverted=scene!=null;
            if(reverted) {scene.Invalidate(invalidate);scene.Dispose();scene=null;}
            LayerDraws=layers.Update(now, options, reading, invalidate, styles);
            legacyDrawn=true;
        }
        LastTileEncodes = 0;
        LastEncodedBytes = LastReusedBytes = 0;
        LastPatchAllocations = 0;
        LastEncodeTicks = 0;
        LastDecodeTicks = 0;
        LastRegionTicks = 0;
        LastRegionDecodes = 0;
        // An aborted sweep may have touched only some frames. Restore every
        // potentially affected interval before constructing another generation.
        for (int i = 0; i < Tiles; i++)
        {
            if (!dirty[i] && !retry[i]) continue;
            pending[pendingCount++] = i;
            retry[i] = false;
            covered[i] = Covers(bounds[i]);
        }
        if (pendingCount == 0) return false;
        if (patchLayout == null || !patchLayout.Matches(covered)) patchLayout = new PatchLayout(Tiles, covered);
        return true;
    }

    private bool Covers(Rectangle tile) {return scene==null?layers.CoversTile(tile,false):scene.Covers(tile);}

    internal void Abort()
    {
        for (int i = 0; i < pendingCount; i++) retry[pending[i]] = true;
    }

    internal void TrimPatches(PreparedFrame[] retired, PreparedFrame[] displayed)
    {
        // The retired bank is no longer leased. Unused arrays have no references
        // in the displayed bank, and can leave the patch budget immediately.
        for (int i = 0; i < Tiles; i++) covered[i] = Covers(bounds[i]);
        for (int index = 0; index < frames.Length; index++)
        {
            Background frame = frames[index];
            if (frame == null) continue;
            SegmentedJpeg old = retired[index] == null ? null : retired[index].Virtual;
            SegmentedJpeg current = displayed[index] == null ? null : displayed[index].Virtual;
            for (int tile = 0; tile < Tiles; tile++)
            {
                if (covered[tile] || (current != null && current.Patches[tile].Length != 0)) continue;
                if (old != null) old.Patches[tile] = default(JpegSlice);
                TileBuffers buffers;
                if (!frame.Buffers.TryGetValue(tile, out buffers)) continue;
                if (buffers.First != null) PatchCapacityBytes -= buffers.First.Length + 32;
                if (buffers.Second != null) PatchCapacityBytes -= buffers.Second.Length + 32;
                frame.Buffers.Remove(tile);
            }
            if (frame.Buffers.Count==0 && frame.PatchSlots!=0)
            {
                MetadataBytes -= frame.PatchSlots * OverlayMemoryPlan.PatchSlotBytes;
                frame.Buffers = new Dictionary<int,TileBuffers>();
                frame.PatchSlots=0;
            }
        }
    }

    private void Invalidate(Rectangle area)
    {
        int right = (area.Right - 1) / TurboJpeg.TileWidth;
        for (int y = area.Top / TurboJpeg.TileHeight; y <= (area.Bottom - 1) / TurboJpeg.TileHeight; y++)
            for (int x = area.Left / TurboJpeg.TileWidth; x <= right; x++)
                dirty[y * Columns + x] = true;
    }

    internal int BuildFrame(int index, PreparedFrame packet, PreparedFrame source, PreparedFrame otherBank, int budget)
    {
        Background frame = frames[index];
        SegmentedJpeg previous = source == null ? null : source.Virtual;
        SegmentedJpeg protectedFrame = otherBank == null ? null : otherBank.Virtual;
        SegmentedJpeg target = packet.Virtual;
        int growth = 0;
        if (target == null || target.Base != frame.Basis.Base || target.Patches.Layout != patchLayout)
        {
            int bytes = OverlayMemoryPlan.PacketMetadata-48+16*patchLayout.Tiles.Length;
            Require(bytes, budget);
            growth = bytes - (target == null ? 0 : OverlayMemoryPlan.PacketMetadata-48+16*target.Patches.Slices.Length);
            target = frame.Basis.ForOverlay(patchLayout);
            budget -= growth;
        }
        if (previous != null && previous.Base == frame.Basis.Base)
        {
            if (previous.Patches.Layout == patchLayout)
            {
                Array.Copy(previous.Patches.Slices, target.Patches.Slices, patchLayout.Tiles.Length);
                target.Length = previous.Length;
                target.PatchBytes = previous.PatchBytes;
            }
            else
            {
                target.Length = frame.Basis.Length;
                target.PatchBytes = 0;
                foreach (int tile in patchLayout.Tiles)
                {
                    JpegSlice slice = previous.Patches[tile];
                    target.Patches[tile] = slice;
                    if (slice.Length == 0) continue;
                    target.PatchBytes += slice.Length;
                    target.Length += slice.Length - frame.Basis.Original(tile).Length;
                }
            }
        }
        else
        {
            Array.Clear(target.Patches.Slices, 0, target.Patches.Slices.Length);
            target.Length = frame.Basis.Length;
            target.PatchBytes = 0;
        }
        long freshBytes = 0;
        bool measure = TransferMetrics.Log.IsEnabled();
        bool plannedRegions=false;
        for (int i = 0; i < pendingCount; i++)
        {
            int id = pending[i];
            int previousLength = target.Patches[id].Length;
            int originalLength = frame.Basis.Original(id).Length;
            if (!covered[id])
            {
                if (previousLength != 0)
                {
                    target.Length += originalLength - previousLength;
                    target.PatchBytes -= previousLength;
                    target.Patches[id] = default(JpegSlice);
                }
                continue;
            }
            Rectangle tile = bounds[id];
            long decoded = measure ? Stopwatch.GetTimestamp() : 0;
            BgrTile cachedTile = CachedTile(frame, id);
            int row = tile.Width * 3, bytes = row * tile.Height;
            if (cachedTile == null)
            {
                if(!plannedRegions)
                {
                    for(int j=0;j<pendingCount;j++)
                    {
                        int tileIndex=pending[j];
                        coldNeeded[tileIndex]=covered[tileIndex] && CachedTile(frame, tileIndex)==null;
                    }
                    plannedRegions=true;
                }
                if (regions.ReconstructGroup(frame.Basis, id, composite, coldNeeded))
                {
                    LastRegionDecodes++;
                    if (measure) LastRegionTicks += Stopwatch.GetTimestamp() - decoded;
                }
            }
            else
            {
                BgrKey key = cachedTile.Key;
                JpegSlice rgb = key.Data;
                if (rgb.Length == bytes) Buffer.BlockCopy(rgb.Data, 0, composite, 0, bytes);
                else if (key.Mode >= PackedHorizontal)
                    TileCodec.DecodePacked(rgb.Data, 0, rgb.Length, composite, row, tile.Height, key.Mode == PackedVertical);
                else
                {
                    TileCodec.Decode(rgb.Data, 0, rgb.Length, composite, bytes);
                    if (key.Mode == Horizontal) TileCodec.Restore(composite, row, tile.Height, false);
                }
            }
            if (measure) LastDecodeTicks += Stopwatch.GetTimestamp() - decoded;
            if(scene==null)layers.Composite(composite,tile);else scene.Blend(composite,tile);
            long began = measure ? Stopwatch.GetTimestamp() : 0;
            int end = codec.EncodeTile(composite, tile.Width, frame.Quality);
            LastTileEncodes++;
            if (measure) LastEncodeTicks += Stopwatch.GetTimestamp() - began;
            int start = ScanStart(codec.Jpeg, end, 0);
            int length = end - start - 2;
            if (length <= 0 || codec.Jpeg[end - 2] != 0xff || codec.Jpeg[end - 1] != 0xd9)
                throw new JpegPipelineException("Ungültiger JPEG-Teilabschnitt.");
            var encoded = new JpegSlice(codec.Jpeg, start, length);
            // The same bytes can occur even for a tile marked dirty (for
            // example when a glyph only changed in a neighbouring tile).
            if (encoded.SameAs(target.Patches[id])) continue;
            if (encoded.SameAs(frame.Basis.Original(id)))
            {
                target.Patches[id] = default(JpegSlice);
                target.Length += originalLength - (previousLength == 0 ? originalLength : previousLength);
                target.PatchBytes -= previousLength;
                continue;
            }
            byte[] leased = protectedFrame == null ? null : protectedFrame.Patches[id].Data;
            TileBuffers buffers;
            if (!frame.Buffers.TryGetValue(id, out buffers) && frame.Buffers.Count == frame.PatchSlots)
            {
                Require(OverlayMemoryPlan.PatchSlotBytes, budget);
                MetadataBytes += OverlayMemoryPlan.PatchSlotBytes;
                frame.PatchSlots++;
            }
            target.Patches[id] = StoreSegment(ref buffers, leased, start, length, budget);
            frame.Buffers[id] = buffers;
            target.Length += length - (previousLength == 0 ? originalLength : previousLength);
            target.PatchBytes += length - previousLength;
            freshBytes += length;
        }
        packet.Bind(target);
        LastEncodedBytes += freshBytes;
        LastReusedBytes += target.Length - frame.Basis.Starts[0] - Tiles * 2 - freshBytes;
        return growth;
    }

    private JpegSlice StoreSegment(ref TileBuffers slot, byte[] leased, int start, int length, int budget)
    {
        // The other bank might still be read even after an error cleared the
        // active pointer. Never mutate whichever storage it references.
        bool useSecond = leased != null && leased == slot.First;
        byte[] buffer = useSecond ? slot.Second : slot.First;
        if (buffer == null || buffer.Length < length)
        {
            int capacity = PatchCapacity(length);
            Require(capacity + 32, budget);
            PatchCapacityBytes += capacity + 32 - (buffer == null ? 0 : buffer.Length + 32);
            buffer = new byte[capacity];
            if (useSecond) slot.Second = buffer;
            else slot.First = buffer;
            LastPatchAllocations++;
        }
        Buffer.BlockCopy(codec.Jpeg, start, buffer, 0, length);
        return new JpegSlice(buffer, 0, length);
    }

    internal static int PatchCapacity(int length) { return (length+127)/128*128; }

    private void Require(int bytes, int budget)
    {
        if(bytes>budget-CacheBytes && BgrBytes!=0)
        {
            bgrLimit=0;
            DropBgr(bytes-(budget-CacheBytes));
        }
        if (bytes > budget - CacheBytes)
            throw new InvalidOperationException("Das Bild passt mit Overlay nicht in das 96-MiB-Arbeitsbudget.");
    }

    private static int ScanStart(byte[] bytes, int length, int interval)
    {
        if (length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8)
            throw new JpegPipelineException("JPEG-Startmarke fehlt.");
        int offset = 2, restart = 0;
        bool baseline = false;
        while (offset + 4 <= length && bytes[offset] == 0xff)
        {
            int marker = bytes[offset + 1];
            int size = bytes[offset + 2] * 256 + bytes[offset + 3];
            if (size < 2 || offset + 2 + size > length) break;
            if (marker == 0xc0) baseline = true;
            if (marker == 0xdd && size == 4) restart = bytes[offset + 4] * 256 + bytes[offset + 5];
            offset += 2 + size;
            if (marker == 0xda && baseline && restart == interval) return offset;
        }
        throw new JpegPipelineException("JPEG-Header entspricht nicht dem Baseline-Restart-Format.");
    }

    internal static void Split(byte[] bytes, int length, int[] starts)
    {
        int cursor = starts[0] = ScanStart(bytes, length, 6);
        for (int i = 1; i <= Tiles; i++)
        {
            int marker;
            do
            {
                cursor = Array.IndexOf(bytes, (byte)0xff, cursor, length - cursor);
                if (cursor < 0 || cursor >= length - 1) throw new JpegPipelineException("JPEG-Restart-Marker fehlt.");
                marker = bytes[cursor + 1];
                cursor += 2;
            } while (marker == 0);
            if (marker != (i == Tiles ? 0xd9 : 0xd0 + (i - 1) % 8))
                throw new JpegPipelineException("Falsche JPEG-Restart-Reihenfolge.");
            starts[i] = cursor;
        }
        if (cursor != length) throw new JpegPipelineException("Unerwartete Daten nach JPEG-EOI.");
    }

    public void Dispose()
    {
        if (layers != null) layers.Dispose();
        if (scene != null) scene.Dispose();
        codec.Dispose();
    }

    private sealed class Background
    {
        internal readonly SegmentedJpeg Basis;
        internal BgrTile[] Rgb;
        internal readonly int Quality;
        internal Dictionary<int,TileBuffers> Buffers = new Dictionary<int,TileBuffers>();
        internal int PatchSlots;

        internal Background(PreparedFrame source, int size)
        {
            Quality = source.BaseQuality == 0 ? 90 : source.BaseQuality;
            Basis=size==0?source.Virtual:new SegmentedJpeg(new byte[size],new int[Tiles+1],false);
        }
    }

    private struct TileBuffers
    {
        internal byte[] First, Second;
    }
}
