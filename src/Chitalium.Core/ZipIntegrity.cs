using System.IO.Compression;

namespace Chitalium.Core;

public static class ZipIntegrity
{
    /// <summary>
    /// Прочита всички файлове в архива и сверява CRC-32 и размера – .NET не го прави сам при разархивиране.
    /// Връща името на първия повреден файл или null.
    /// </summary>
    public static async Task<string?> FindDamagedAsync(ZipArchive zip, CancellationToken ct = default)
    {
        var buffer = new byte[128 * 1024];
        foreach (var e in zip.Entries)
        {
            try
            {
                await using var s = e.Open();
                uint crc = 0;
                long length = 0;
                int n;
                while ((n = await s.ReadAsync(buffer, ct)) > 0)
                {
                    crc = Crc32.Append(crc, buffer.AsSpan(0, n));
                    length += n;
                }
                if (crc != e.Crc32 || length != e.Length) return e.FullName;
            }
            catch (InvalidDataException)
            {
                return e.FullName;
            }
        }
        return null;
    }
}
