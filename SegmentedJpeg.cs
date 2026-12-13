using System;
using System.IO;

internal struct JpegSlice
{
    internal readonly byte[] Data;
    internal readonly int Start, Length;

    internal JpegSlice(byte[] data, int start, int length)
    {
        Data = data;
        Start = start;
        Length = length;
    }

    internal bool SameAs(JpegSlice other)
    {
        return Length == other.Length && (Length == 0 ||
            (Data == other.Data && Start == other.Start) ||
            SegmentedJpeg.Equal(Data, Start, other.Data, other.Start, Length));
    }

    internal int ContentHash()
    {
        unchecked
        {
            int hash = Length;
            if (Length < 16)
            {
                for (int i = 0; i < Length; i++) hash = hash * 31 + Data[Start + i];
                return hash;
            }
            for (int i = 0; i < 16; i++) hash = hash * 31 + Data[Start + i * (Length - 1) / 15];
            return hash;
        }
    }
}

// All frames in a generation share this tile-to-slot map. Each frame stores
// slices only for tiles touched by the overlay.
internal sealed class PatchLayout
{
    internal readonly short[] Slots;
    internal readonly int[] Tiles;

    internal PatchLayout(int count, bool[] included = null)
    {
        Slots = new short[count];
        int used = 0;
        for (int i = 0; i < count; i++)
            Slots[i] = included == null || included[i] ? (short)used++ : (short)-1;
        Tiles = new int[used];
        for (int i = 0; i < count; i++) if (Slots[i] >= 0) Tiles[Slots[i]] = i;
    }

    internal bool Matches(bool[] included)
    {
        for (int i = 0; i < Slots.Length; i++)
            if ((Slots[i] >= 0) != included[i]) return false;
        return true;
    }
}

internal sealed class PatchTable
{
    internal readonly PatchLayout Layout;
    internal readonly JpegSlice[] Slices;

    internal PatchTable(PatchLayout layout)
    {
        Layout = layout;
        Slices = new JpegSlice[layout.Tiles.Length];
    }

    internal int Length { get { return Layout.Slots.Length; } }

    internal JpegSlice this[int tile]
    {
        get { int slot = Layout.Slots[tile]; return slot < 0 ? default(JpegSlice) : Slices[slot]; }
        set { int slot = Layout.Slots[tile]; if (slot >= 0) Slices[slot] = value; }
    }
}

// The bases include original restart markers. Published overrides and their
// backing arrays remain immutable until the publisher can reuse that bank.
internal sealed class SegmentedJpeg
{
    private static readonly byte[] Markers =
        { 255, 208, 255, 209, 255, 210, 255, 211, 255, 212, 255, 213, 255, 214, 255, 215, 255, 217 };
    internal readonly byte[] Base;
    internal readonly int[] Starts;
    internal readonly PatchTable Patches;
    private readonly JpegSlice[] shared;
    private readonly short[] references;
    internal int Length, PatchBytes;

    internal SegmentedJpeg(byte[] basis, int[] starts, bool patchable = true)
    {
        Base = basis;
        Starts = starts;
        Patches = patchable ? new PatchTable(new PatchLayout(starts.Length - 1)) : null;
        Length = basis.Length;
    }

    private SegmentedJpeg(byte[] basis,int[] starts,JpegSlice[] shared,short[] references,int length,PatchLayout layout)
    {
        Base=basis;
        Starts=starts;
        Patches=layout==null?null:new PatchTable(layout);
        this.shared=shared;
        this.references=references;
        Length=length;
    }

    internal SegmentedJpeg ForOverlay(PatchLayout layout)
    {
        return new SegmentedJpeg(Base,Starts,shared,references,Length,layout);
    }

    internal int ResidentBytes { get { return Base.Length+Starts.Length*4+128+(shared==null?0:shared.Length*16+references.Length*2+64); } }
    internal bool IsShared { get { return shared!=null; } }

    internal sealed class RestartHistory
    {
        private readonly PreparedFrame[] recent=new PreparedFrame[8];
        private readonly JpegSlice[] matches=new JpegSlice[DirtyJpeg.Tiles];
        private int next;

        internal void Clear()
        {
            Array.Clear(recent,0,recent.Length);
            Array.Clear(matches,0,matches.Length);
            next=0;
        }

        internal void Add(PreparedFrame frame)
        {
            SegmentedJpeg basis=frame.Virtual;
            if(frame.BaseQuality==0 || basis.IsShared || basis.Starts.Length!=matches.Length+1)return;
            int count=matches.Length, saved=0, matched=0;
            for(int i=0;i<count;i++)
            {
                var item=basis.Original(i);
                matches[i]=default(JpegSlice);
                for(int age=0;age<recent.Length;age++)
                {
                    var previous=recent[(next+recent.Length-1-age)%recent.Length];
                    if(previous==null)break;
                    if(previous.BaseQuality!=frame.BaseQuality)continue;
                    var candidate=previous.Virtual.Original(i);
                    if(!item.SameAs(candidate))continue;
                    matches[i]=candidate;
                    saved+=item.Length+2;
                    matched++;
                    break;
                }
            }
            if(saved>count*2+matched*16+192)
            {
                var data=new byte[basis.Base.Length-saved];
                var slices=new JpegSlice[matched];
                var indices=new short[count];
                var starts=new int[count+1];
                starts[0]=basis.Starts[0];
                Buffer.BlockCopy(basis.Base,0,data,0,starts[0]);
                int slot=0;
                for(int i=0;i<count;i++)
                {
                    starts[i+1]=starts[i];
                    if(matches[i].Length!=0)
                    {
                        indices[i]=(short)(slot+1);
                        slices[slot++]=matches[i];
                        continue;
                    }
                    int length=basis.Starts[i+1]-basis.Starts[i];
                    Buffer.BlockCopy(basis.Base,basis.Starts[i],data,starts[i],length);
                    starts[i+1]+=length;
                }
                frame.Bind(new SegmentedJpeg(data,starts,slices,indices,basis.Length,null));
            }
            recent[next]=frame;
            next=(next+1)%recent.Length;
        }
    }

    internal JpegSlice Original(int index)
    {
        if(references!=null && references[index]!=0)return shared[references[index]-1];
        return new JpegSlice(Base, Starts[index], Starts[index + 1] - Starts[index] - 2);
    }

    internal void WriteTo(Stream stream)
    {
        if(shared==null && Patches==null) { stream.Write(Base,0,Length);return; }
        stream.Write(Base,0,Starts[0]);
        int count=Starts.Length-1;
        for(int i=0;i<count;i++)
        {
            var slice=Patches!=null && Patches[i].Length!=0?Patches[i]:Original(i);
            stream.Write(slice.Data,slice.Start,slice.Length);
            stream.Write(Markers,i==count-1?16:i%8*2,2);
        }
    }

    internal bool SameAs(SegmentedJpeg other)
    {
        if (Length != other.Length) return false;
        if (Base == other.Base)
        {
            if (Patches != null && other.Patches != null && Patches.Layout == other.Patches.Layout)
            {
                for (int i = 0; i < Patches.Slices.Length; i++)
                {
                    JpegSlice left = Patches.Slices[i], right = other.Patches.Slices[i];
                    if (left.Length == 0 && right.Length == 0) continue;
                    int tile = Patches.Layout.Tiles[i];
                    if (!(left.Length == 0 ? Original(tile) : left).SameAs(right.Length == 0 ? Original(tile) : right))
                        return false;
                }
                return true;
            }
            if (Patches == null && other.Patches == null) return true;
        }
        return CompareWire(other);
    }

    private bool CompareWire(SegmentedJpeg other)
    {
        var first = new Reader(this);
        var second = new Reader(other);
        return first.SameAs(ref second);
    }

    internal static unsafe bool Equal(byte[] left, int start, byte[] right, int offset, int count)
    {
        fixed (byte* a = left, b = right)
        {
            byte* p = a + start, q = b + offset;
            while (count >= 8)
            {
                if (*(ulong*)p != *(ulong*)q) return false;
                p += 8;
                q += 8;
                count -= 8;
            }
            while (count-- != 0)
                if (*p++ != *q++) return false;
            return true;
        }
    }

    internal struct Reader
    {
        private readonly SegmentedJpeg frame;
        private int interval, start, remaining, patchCursor;
        private byte[] data;
        private bool marker;

        internal Reader(SegmentedJpeg frame)
        {
            this.frame = frame;
            interval = 0;
            start = 0;
            remaining = frame.Patches == null && !frame.IsShared ? frame.Length : frame.Starts[0];
            data = frame.Base;
            marker = false;
            patchCursor = 0;
        }

        private bool Next()
        {
            if (frame.Patches == null && !frame.IsShared) return false;
            int count = frame.Starts.Length-1;
            if (interval > count) return false;
            if (marker)
            {
                data = Markers;
                start = interval == count ? 16 : (interval - 1) % 8 * 2;
                remaining = 2;
                if (interval == count) interval++;
                marker = false;
                return true;
            }
            JpegSlice patch = frame.Patches==null?default(JpegSlice):frame.Patches[interval];
            if(patch.Length==0 && frame.references!=null && frame.references[interval]!=0)
                patch=frame.shared[frame.references[interval]-1];
            if (patch.Length != 0)
            {
                data = patch.Data;
                start = patch.Start;
                remaining = patch.Length;
                interval++;
            }
            else
            {
                data = frame.Base;
                start = frame.Starts[interval];
                if (frame.references == null)
                {
                    var patches = frame.Patches;
                    while (patchCursor < patches.Slices.Length &&
                        (patches.Layout.Tiles[patchCursor] <= interval || patches.Slices[patchCursor].Length == 0))
                        patchCursor++;
                    interval = patchCursor == patches.Slices.Length ? count : patches.Layout.Tiles[patchCursor];
                }
                else
                {
                    do { interval++; }
                    while (interval < count && (frame.Patches==null || frame.Patches[interval].Length==0) &&
                        frame.references[interval]==0);
                }
                remaining = frame.Starts[interval] - 2 - start;
            }
            marker = true;
            return true;
        }

        internal void CopyTo(byte[] destination, int offset, int count)
        {
            while (count != 0)
            {
                if (remaining == 0 && !Next()) throw new InvalidDataException("JPEG-Segmente sind unvollständig.");
                int step = Math.Min(count, remaining);
                Buffer.BlockCopy(data, start, destination, offset, step);
                start += step;
                remaining -= step;
                offset += step;
                count -= step;
            }
        }

        internal bool SameAs(ref Reader other)
        {
            while (true)
            {
                bool left = remaining != 0 || Next();
                bool right = other.remaining != 0 || other.Next();
                if (!left || !right) return left == right;
                int count = Math.Min(remaining, other.remaining);
                if (!Equal(data, start, other.data, other.start, count)) return false;
                start += count;
                other.start += count;
                remaining -= count;
                other.remaining -= count;
            }
        }

        internal bool Match(byte[] block, int offset, int length)
        {
            while (length != 0)
            {
                if (remaining == 0 && !Next()) return false;
                int count = Math.Min(length, remaining);
                if (!Equal(data, start, block, offset, count)) return false;
                start += count;
                remaining -= count;
                offset += count;
                length -= count;
            }
            return true;
        }
    }
}
