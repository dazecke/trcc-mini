using System;
using System.IO;

// Independent LZ4 blocks for fixed-size BGR tiles. The encoder is used once
// during preparation. The decoder writes to the existing composition scratch.
internal sealed unsafe class TileCodec
{
    private const int HashSize = 4096;
    private const int TileEpoch = 8192;
    private readonly int[] positions = new int[HashSize];
    private int epoch;

    internal int Encode(byte[] source, int length, byte[] output)
    {
        if (epoch > int.MaxValue - 2 * TileEpoch)
        {
            Array.Clear(positions, 0, positions.Length);
            epoch = 0;
        }
        epoch += TileEpoch;
        int anchor = 0, position = 0, written = 0;
        fixed (byte* data = source)
        {
            while (position <= length - 12)
            {
                uint word = *(uint*)(data + position);
                int hash = (int)(word * 2654435761U >> 20);
                int candidate = positions[hash] - epoch;
                positions[hash] = epoch + position;
                if (candidate < 0 || *(uint*)(data + candidate) != word)
                {
                    position++;
                    continue;
                }
                int literals = position - anchor, match = 4;
                while (position + match < length - 5 && source[position + match] == source[candidate + match])
                    match++;
                int distance = position - candidate;
                output[written++] = (byte)(Math.Min(literals, 15) << 4 | Math.Min(match - 4, 15));
                if (literals >= 15) WriteLength(output, ref written, literals - 15);
                Buffer.BlockCopy(source, anchor, output, written, literals);
                written += literals;
                output[written++] = (byte)distance;
                output[written++] = (byte)(distance >> 8);
                if (match >= 19) WriteLength(output, ref written, match - 19);
                if (written >= length) return length;
                anchor = position += match;
            }
        }
        int tail = length - anchor;
        output[written++] = (byte)(Math.Min(15, tail) << 4);
        if (tail >= 15) WriteLength(output, ref written, tail - 15);
        Buffer.BlockCopy(source, anchor, output, written, tail);
        return Math.Min(length, written + tail);
    }

    private static void WriteLength(byte[] output, ref int offset, int length)
    {
        while (length >= 255)
        {
            output[offset++] = 255;
            length -= 255;
        }
        output[offset++] = (byte)length;
    }

    private static int ReadLength(byte[] input, ref int offset, int end, int value)
    {
        if (value != 15) return value;
        int next;
        do
        {
            if (offset == end) throw InvalidTile();
            next = input[offset++];
            value += next;
        } while (next == 255);
        return value;
    }

    internal static void Decode(byte[] source, int offset, int length, byte[] target, int bytes)
    {
        int end = offset + length, written = 0;
        while (offset < end)
        {
            int token = source[offset++];
            int literals = ReadLength(source, ref offset, end, token >> 4);
            if (literals > end - offset || literals > bytes - written) throw InvalidTile();
            if (literals != 0) Buffer.BlockCopy(source, offset, target, written, literals);
            offset += literals;
            written += literals;
            if (offset == end) break;
            if (end - offset < 2) throw InvalidTile();
            int distance = source[offset] | source[offset + 1] << 8;
            offset += 2;
            int match = ReadLength(source, ref offset, end, token & 15) + 4;
            if (distance == 0 || distance > written || match > bytes - written) throw InvalidTile();
            int start = written - distance;
            while (match != 0)
            {
                int count = Math.Min(match, written - start);
                Buffer.BlockCopy(target, start, target, written, count);
                written += count;
                match -= count;
            }
        }
        if (written != bytes) throw InvalidTile();
    }

    internal static void Difference(byte[] source, byte[] target, int row, int height, bool vertical)
    {
        if (vertical)
        {
            Buffer.BlockCopy(source, 0, target, 0, row);
            for (int i = row; i < row * height; i++) target[i] = (byte)(source[i] - source[i - row]);
            return;
        }
        for (int y = 0; y < row * height; y += row)
        {
            target[y] = source[y];
            target[y + 1] = source[y + 1];
            target[y + 2] = source[y + 2];
            for (int i = y + 3; i < y + row; i++) target[i] = (byte)(source[i] - source[i - 3]);
        }
    }

    internal static void Restore(byte[] target, int row, int height, bool vertical)
    {
        if (vertical)
        {
            for (int i = row; i < row * height; i++) target[i] = (byte)(target[i] + target[i - row]);
            return;
        }
        for (int y = 0; y < row * height; y += row)
            for (int i = y + 3; i < y + row; i++) target[i] = (byte)(target[i] + target[i - 3]);
    }

    // Half-byte residuals cover -7..7. Code 15 reads an escaped full byte.
    // The fixed code plane allows independent decoding without a bit reader.
    internal static int PackResiduals(byte[] source, int bytes, byte[] target)
    {
        int extra = (bytes + 1) / 2;
        for (int i = 0; i < bytes; i++)
        {
            int signed = (sbyte)source[i];
            int code = signed + 7;
            if ((uint)code >= 15)
            {
                if (extra >= bytes - 1) return bytes;
                target[extra++] = source[i];
                code = 15;
            }
            if ((i & 1) == 0) target[i / 2] = (byte)code;
            else target[i / 2] |= (byte)(code << 4);
        }
        return extra;
    }

    internal static void DecodePacked(byte[] source, int offset, int length, byte[] target, int row, int height, bool vertical)
    {
        int bytes = row * height;
        if (row < 4 || (row & 1) != 0 || bytes > target.Length ||
            offset < 0 || length < bytes / 2 || length > source.Length - offset) throw InvalidTile();
        fixed (byte* start = source, pixels = target)
        {
            byte* codes = start + offset, extra = codes + bytes / 2, end = codes + length;
            int left = 0, delta = vertical ? row : 3;
            for (int y = 0; y < height; y++)
            {
                int first = vertical ? (y == 0 ? row : 0) : 4;
                for (int i = left; i < left + first; i += 2)
                {
                    int a, b;
                    ReadPair(*codes++, ref extra, end, out a, out b);
                    pixels[i] = (byte)a;
                    pixels[i + 1] = (byte)(!vertical && i == left + 2 ? b + pixels[left] : b);
                }
                for (int i = left + first; i < left + row; i += 2)
                {
                    int a, b;
                    ReadPair(*codes++, ref extra, end, out a, out b);
                    pixels[i] = (byte)(pixels[i - delta] + a);
                    pixels[i + 1] = (byte)(pixels[i + 1 - delta] + b);
                }
                left += row;
            }
            if (extra != end) throw InvalidTile();
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void ReadPair(int code, ref byte* extra, byte* end, out int a, out int b)
    {
        a = (code & 15) - 7;
        b = (code >> 4) - 7;
        if (a == 8)
        {
            if (extra == end) throw InvalidTile();
            a = *extra++;
        }
        if (b == 8)
        {
            if (extra == end) throw InvalidTile();
            b = *extra++;
        }
    }

    private static InvalidDataException InvalidTile() { return new InvalidDataException("Ungültige BGR-Kacheldaten."); }
}
