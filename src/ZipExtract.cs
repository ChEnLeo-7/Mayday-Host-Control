using System;
using System.IO;

namespace MaydayHostControl
{
    // 极简 zip 读取器。
    // 游戏自带的 Mono 是 net35 裁剪版，没有 System.IO.Compression.ZipFile，
    // 因此自己解析中央目录 + DeflateStream 解压单个条目（只支持 store / deflate）。
    internal static class ZipExtract
    {
        private const uint LocalSig = 0x04034b50;
        private const uint CentralSig = 0x02014b50;
        private const uint EocdSig = 0x06054b50;

        internal static bool Contains(string archivePath, string suffix)
        {
            return Extract(archivePath, suffix, null);
        }

        // 把名字以 suffix 结尾（忽略大小写）的条目解出来；destFile 为 null 时只做存在性检查。
        internal static bool Extract(string archivePath, string suffix, string destFile)
        {
            if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath)) return false;
            byte[] data;
            try { data = File.ReadAllBytes(archivePath); }
            catch (Exception e)
            {
                Plugin.LogEvent("zip-read-error", e.GetType().Name + ": " + e.Message);
                return false;
            }
            if (data.Length < 22) return false;

            var eocd = FindEocd(data);
            if (eocd < 0) return false;
            long total = ReadUInt16(data, eocd + 10);
            long cdOffset = ReadUInt32(data, eocd + 16);
            if (cdOffset < 0 || cdOffset >= data.Length) return false;

            long pos = cdOffset;
            for (long i = 0; i < total; i++)
            {
                if (pos + 46 > data.Length) return false;
                if (ReadUInt32(data, pos) != CentralSig) return false;
                var method = ReadUInt16(data, pos + 10);
                long compressedSize = ReadUInt32(data, pos + 20);
                long uncompressedSize = ReadUInt32(data, pos + 24);
                var nameLen = ReadUInt16(data, pos + 28);
                var extraLen = ReadUInt16(data, pos + 30);
                var commentLen = ReadUInt16(data, pos + 32);
                long localOffset = ReadUInt32(data, pos + 42);
                if (pos + 46 + nameLen > data.Length) return false;
                var name = System.Text.Encoding.UTF8.GetString(data, (int)(pos + 46), (int)nameLen).Replace('\\', '/');

                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    if (destFile == null) return true;
                    if (localOffset + 30 > data.Length) return false;
                    if (ReadUInt32(data, localOffset) != LocalSig) return false;
                    var localNameLen = ReadUInt16(data, localOffset + 26);
                    var localExtraLen = ReadUInt16(data, localOffset + 28);
                    long start = localOffset + 30 + localNameLen + localExtraLen;
                    if (start + compressedSize > data.Length) return false;

                    if (method == 0)
                    {
                        using (var output = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None))
                            output.Write(data, (int)start, (int)compressedSize);
                        return true;
                    }
                    if (method == 8)
                    {
                        // zip 里存的是裸 deflate（无 zlib 头），DeflateStream 正好对应。
                        using (var input = new MemoryStream(data, (int)start, (int)compressedSize, false))
                        using (var inflate = new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress))
                        using (var output = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var buffer = new byte[81920];
                            int read;
                            long written = 0;
                            while ((read = inflate.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                output.Write(buffer, 0, read);
                                written += read;
                                if (uncompressedSize > 0 && written > uncompressedSize) break;
                            }
                        }
                        return File.Exists(destFile) && new FileInfo(destFile).Length > 0;
                    }
                    Plugin.LogEvent("zip-unsupported-method", name + " method=" + method);
                    return false;
                }
                pos += 46 + nameLen + extraLen + commentLen;
            }
            return false;
        }

        private static long FindEocd(byte[] data)
        {
            var limit = Math.Max(0, data.Length - 65557);
            for (var i = data.Length - 22; i >= limit; i--)
            {
                if (data[i] == 0x50 && data[i + 1] == 0x4b && data[i + 2] == 0x05 && data[i + 3] == 0x06) return i;
            }
            return -1;
        }

        private static int ReadUInt16(byte[] data, long offset)
        {
            return data[offset] | (data[offset + 1] << 8);
        }

        private static long ReadUInt32(byte[] data, long offset)
        {
            return (long)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24)) & 0xFFFFFFFFL;
        }
    }
}
