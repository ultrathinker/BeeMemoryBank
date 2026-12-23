using System.IO.Compression;
using System.Text;

namespace BeeMemoryBank.Core.Tests;

/// <summary>
/// Builders for the hostile archives the import services have to survive. Kept out of the two
/// import test classes because both need the same shapes and one of them (the forged size field)
/// is fiddly enough that having two copies would invite them to drift apart.
/// </summary>
internal static class ZipBombFixtures
{
    internal const int OneMb = 1024 * 1024;

    internal static byte[] BuildArchive(Action<ZipArchive> populate)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            populate(zip);
        return ms.ToArray();
    }

    internal static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    /// <summary>
    /// Adds an entry of <paramref name="megabytes"/> MB of a single repeated character. Deflate
    /// squeezes that to roughly a thousandth of its size, which is the whole point: the archive
    /// stays small enough to sail through the endpoint's upload limit while the entry expands
    /// far past what the node can hold.
    /// </summary>
    internal static void AddFiller(ZipArchive zip, string name, int megabytes,
        CompressionLevel level = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(name, level);
        using var stream = entry.Open();
        var chunk = new byte[OneMb];
        chunk.AsSpan().Fill((byte)'a');
        for (var i = 0; i < megabytes; i++) stream.Write(chunk);
    }

    /// <summary>
    /// Rewrites the "uncompressed size" field in the archive's local file headers and central
    /// directory headers, leaving the compressed size (and the data itself) untouched — the
    /// archive now DECLARES <paramref name="declaredBytes"/> while still handing out every byte
    /// it physically holds.
    ///
    /// <para>
    /// Only meaningful for a STORED entry on runtimes where <c>ZipArchive</c> streams a stored
    /// entry by its compressed size (.NET &lt;= 10.0.15). .NET bounds a deflated entry by the
    /// declared size; starting with .NET 10.0.16 it also caps a stored entry at the declared
    /// central-directory size (returning EOF after <paramref name="declaredBytes"/>), and .NET 11+
    /// fails CRC32 validation with <see cref="InvalidDataException"/>.
    /// </para>
    ///
    /// <para>
    /// The scan is signature-based, which is safe here only because the payload is repeated
    /// filler that cannot contain a "PK" header signature.
    /// </para>
    /// </summary>
    internal static void ForgeDeclaredUncompressedSize(byte[] archive, uint declaredBytes)
    {
        const int localHeaderUncompressedSizeOffset = 22;
        const int centralHeaderUncompressedSizeOffset = 24;

        var forged = BitConverter.GetBytes(declaredBytes);
        var patched = 0;
        for (var i = 0; i + 30 <= archive.Length; i++)
        {
            if (archive[i] != 0x50 || archive[i + 1] != 0x4B) continue;

            if (archive[i + 2] == 0x03 && archive[i + 3] == 0x04)
            {
                forged.CopyTo(archive, i + localHeaderUncompressedSizeOffset);
                patched++;
            }
            else if (archive[i + 2] == 0x01 && archive[i + 3] == 0x02)
            {
                forged.CopyTo(archive, i + centralHeaderUncompressedSizeOffset);
                patched++;
            }
        }

        if (patched == 0)
            throw new InvalidOperationException("No ZIP headers found to forge — the fixture is broken.");
    }

    /// <summary>Confirms the forged archive really does lie, so a failing bomb test can never be
    /// mistaken for "the fixture silently stopped being hostile".</summary>
    internal static (long declared, long compressed) DeclaredSizeOf(byte[] archive, string entryName)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException($"No entry '{entryName}'.");
        return (entry.Length, entry.CompressedLength);
    }

    /// <summary>
    /// Reads <paramref name="entryName"/> directly through <see cref="ZipArchive"/> to observe what
    /// the current .NET runtime actually emits (all physical bytes on .NET &lt;= 10.0.15, truncated
    /// to the declared length on .NET 10.0.16, or <see cref="InvalidDataException"/> on CRC mismatch).
    /// </summary>
    internal static (long bytesRead, Exception? error) MeasureActualEntryBytes(byte[] archive, string entryName)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var entry = zip.GetEntry(entryName) ?? throw new InvalidOperationException($"No entry '{entryName}'.");
        using var stream = entry.Open();
        var buffer = new byte[81920];
        long total = 0;
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                total += read;
            return (total, null);
        }
        catch (InvalidDataException ex)
        {
            return (total, ex);
        }
    }
}
