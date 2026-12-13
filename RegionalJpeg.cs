using System;

// An interval is six 4:2:0 MCUs. Surround the requested interval with the
// original neighbours so fancy chroma upsampling sees the same edge samples.
internal sealed class RegionalJpeg
{
    private const int TileWidth = TurboJpeg.TileWidth, TileHeight = TurboJpeg.TileHeight;
    private const int Columns = (TurboJpeg.Width + TileWidth - 1) / TileWidth;
    private const int Rows = TurboJpeg.Height / TileHeight;
    private const int GroupRows = 8;
    private readonly TurboJpeg codec;
    internal const int ScratchBytes = 5 * TileWidth * (GroupRows + 2) * TileHeight * 3;
    private readonly byte[] pixels = new byte[ScratchBytes];
    private SegmentedJpeg basis;
    private int left, top, right, bottom, pitch;

    internal RegionalJpeg(TurboJpeg codec) { this.codec = codec; }

    internal void Reconstruct(byte[] jpeg, int[] starts, int tile, byte[] target, bool neighbors = true)
    {
        int x = tile % Columns, y = tile / Columns;
        Decode(new SegmentedJpeg(jpeg,starts,false),x,y,x,y,neighbors);
        CopyTile(x, y, target);
    }

    internal bool ReconstructGroup(SegmentedJpeg jpeg, int tile, byte[] target, bool[] needed)
    {
        int x = tile % Columns, y = tile / Columns;
        bool decode = jpeg != basis ||
            x < left + (left == 0 ? 0 : 1) || x > right - (right == Columns - 1 ? 0 : 1) ||
            y < top + (top == 0 ? 0 : 1) || y > bottom - (bottom == Rows - 1 ? 0 : 1);
        if (decode)
        {
            int first = x, last = x, finalRow = y;
            int minX = Math.Max(0, x - 1), maxX = Math.Min(Columns - 1, x + 1);
            for (int row = y; row < Rows && row < y + GroupRows; row++)
                for (int column = minX; column <= maxX; column++)
                    if (needed[row * Columns + column])
                    {
                        first = Math.Min(first, column);
                        last = Math.Max(last, column);
                        finalRow = row;
                    }
            Decode(jpeg, first, y, last, finalRow, true);
        }
        CopyTile(x, y, target);
        return decode;
    }

    private void Decode(SegmentedJpeg jpeg, int minX, int minY, int maxX, int maxY, bool neighbors)
    {
        basis = null;
        left = neighbors ? Math.Max(0, minX - 1) : minX;
        top = neighbors ? Math.Max(0, minY - 1) : minY;
        right = neighbors ? Math.Min(Columns - 1, maxX + 1) : maxX;
        bottom = neighbors ? Math.Min(Rows - 1, maxY + 1) : maxY;
        int width = Math.Min(TurboJpeg.Width, (right + 1) * TileWidth) - left * TileWidth;
        int height = (bottom - top + 1) * TileHeight;
        int length = jpeg.Starts[0];
        byte[] region = codec.Jpeg;
        Buffer.BlockCopy(jpeg.Base, 0, region, 0, length);
        for (int i = 2; i + 8 < length;)
        {
            int marker = region[i + 1];
            if (marker == 0xc0)
            {
                region[i + 5] = (byte)(height >> 8);
                region[i + 6] = (byte)height;
                region[i + 7] = (byte)(width >> 8);
                region[i + 8] = (byte)width;
                break;
            }
            i += 2 + region[i + 2] * 256 + region[i + 3];
        }
        int restart = 0;
        for (int row = top; row <= bottom; row++)
            for (int column = left; column <= right; column++)
            {
                int id = row * Columns + column;
                var slice=jpeg.Original(id);
                if (slice.Length+2 > region.Length - length) throw new JpegPipelineException("JPEG-Regionspuffer überschritten.");
                Buffer.BlockCopy(slice.Data,slice.Start,region,length,slice.Length);
                length+=slice.Length;
                region[length++] = 255;
                region[length++] = (byte)(row == bottom && column == right ? 217 : 208 + (restart++ & 7));
            }
        codec.DecodePixels(region, length, pixels, width, height);
        pitch = width * 3;
        if (neighbors) basis = jpeg;
    }

    private void CopyTile(int x, int y, byte[] target)
    {
        int offset = (y - top) * TileHeight * pitch + (x - left) * TileWidth * 3;
        int tileBytes = Math.Min(TurboJpeg.Width - x * TileWidth, TileWidth) * 3;
        for (int row = 0; row < TileHeight; row++)
            Buffer.BlockCopy(pixels, offset + row * pitch, target, row * tileBytes, tileBytes);
    }
}
