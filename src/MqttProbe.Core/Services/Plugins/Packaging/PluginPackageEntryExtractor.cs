using System.IO.Hashing;

namespace MqttProbe.Core.Services.Plugins.Packaging;

internal static class PluginPackageEntryExtractor
{
    internal const int BufferSize = 81920;

    public static long Copy(
        Stream source,
        Stream destination,
        byte[] buffer,
        long runningTotal,
        long maxTotal,
        long declaredLength,
        uint declaredCrc32,
        CancellationToken ct)
    {
        var crc = new Crc32();
        long written = 0;
        int read;

        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();

            if (read > maxTotal - runningTotal)
            {
                throw new PluginPackageExpansionLimitExceededException(
                    $"Package expands to more than the permitted {maxTotal} uncompressed bytes.");
            }

            destination.Write(buffer, 0, read);
            crc.Append(buffer.AsSpan(0, read));
            runningTotal += read;
            written += read;
        }

        // ZipArchive does not verify entry CRCs. Stored metadata is checked before
        // extraction, so a mismatch here means the extracted bytes disagree with it.
        if (written != declaredLength || crc.GetCurrentHashAsUInt32() != declaredCrc32)
        {
            throw new PluginPackageIntegrityException(
                "Package entry contents do not match the archive's declared length and checksum.");
        }

        return runningTotal;
    }
}
