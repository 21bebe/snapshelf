using System.Buffers.Binary;

namespace Snapshelf.Services;

/// <summary>
/// Reads only the first bytes of an image file to get its pixel size,
/// without decoding the image (fast and almost no memory).
/// </summary>
public static class ImageHeader
{
    public static bool TryRead(string path, out int width, out int height)
    {
        width = height = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            Span<byte> b = stackalloc byte[32];
            int n = fs.ReadAtLeast(b, 32, throwOnEndOfStream: false);
            if (n < 10) return false;

            // PNG
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && n >= 24)
            {
                width = BinaryPrimitives.ReadInt32BigEndian(b[16..]);
                height = BinaryPrimitives.ReadInt32BigEndian(b[20..]);
                return Valid(width, height);
            }
            // GIF
            if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F')
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(b[6..]);
                height = BinaryPrimitives.ReadUInt16LittleEndian(b[8..]);
                return Valid(width, height);
            }
            // BMP
            if (b[0] == 'B' && b[1] == 'M' && n >= 26)
            {
                width = BinaryPrimitives.ReadInt32LittleEndian(b[18..]);
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(b[22..]));
                return Valid(width, height);
            }
            // WebP
            if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' &&
                b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P' && n >= 30)
            {
                if (b[12] == 'V' && b[13] == 'P' && b[14] == '8' && b[15] == ' ')
                {
                    width = BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3FFF;
                    height = BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3FFF;
                }
                else if (b[12] == 'V' && b[13] == 'P' && b[14] == '8' && b[15] == 'L')
                {
                    width = 1 + (((b[22] & 0x3F) << 8) | b[21]);
                    height = 1 + (((b[24] & 0x0F) << 10) | (b[23] << 2) | ((b[22] & 0xC0) >> 6));
                }
                else if (b[12] == 'V' && b[13] == 'P' && b[14] == '8' && b[15] == 'X')
                {
                    width = 1 + (b[24] | (b[25] << 8) | (b[26] << 16));
                    height = 1 + (b[27] | (b[28] << 8) | (b[29] << 16));
                }
                return Valid(width, height);
            }
            // JPEG
            if (b[0] == 0xFF && b[1] == 0xD8)
            {
                fs.Position = 2;
                return ReadJpeg(fs, out width, out height);
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool Valid(int w, int h) => w > 0 && h > 0 && w < 200_000 && h < 200_000;

    private static bool ReadJpeg(FileStream fs, out int width, out int height)
    {
        width = height = 0;
        int orientation = 1;
        Span<byte> hdr = stackalloc byte[8];
        while (true)
        {
            int c = fs.ReadByte();
            if (c < 0) return false;
            if (c != 0xFF) continue;
            int marker;
            do { marker = fs.ReadByte(); } while (marker == 0xFF);
            if (marker < 0) return false;
            if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (marker == 0xD9 || marker == 0xDA) return false; // end / start of scan before size found

            if (fs.ReadAtLeast(hdr[..2], 2, false) < 2) return false;
            int len = BinaryPrimitives.ReadUInt16BigEndian(hdr);
            if (len < 2) return false;
            long next = fs.Position + len - 2;

            bool isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isSof)
            {
                if (fs.ReadAtLeast(hdr[..5], 5, false) < 5) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(hdr[1..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(hdr[3..]);
                if (orientation >= 5 && orientation <= 8) (width, height) = (height, width);
                return Valid(width, height);
            }
            if (marker == 0xE1 && len > 16 && len < 70_000)
            {
                var data = new byte[len - 2];
                if (fs.ReadAtLeast(data, data.Length, false) == data.Length)
                    orientation = ReadExifOrientation(data);
            }
            fs.Position = next;
        }
    }

    private static int ReadExifOrientation(byte[] d)
    {
        try
        {
            if (d.Length < 14 || d[0] != 'E' || d[1] != 'x' || d[2] != 'i' || d[3] != 'f') return 1;
            var t = d.AsSpan(6);
            bool le = t[0] == 'I';
            int Read16(ReadOnlySpan<byte> s) => le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
            int Read32(ReadOnlySpan<byte> s) => le ? BinaryPrimitives.ReadInt32LittleEndian(s) : BinaryPrimitives.ReadInt32BigEndian(s);
            int ifd = Read32(t[4..]);
            if (ifd < 8 || ifd + 2 > t.Length) return 1;
            int count = Read16(t[ifd..]);
            for (int i = 0; i < count; i++)
            {
                int e = ifd + 2 + i * 12;
                if (e + 12 > t.Length) break;
                if (Read16(t[e..]) == 0x0112) return Read16(t[(e + 8)..]);
            }
        }
        catch
        {
        }
        return 1;
    }
}
