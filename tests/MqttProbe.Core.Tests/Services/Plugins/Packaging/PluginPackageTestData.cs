using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using MqttProbe.Core.Services.Plugins.Packaging;
using MqttProbe.Core.Services.Plugins.Protobuf;

namespace MqttProbe.Core.Tests.Services.Plugins.Packaging;

internal static class PluginPackageTestData
{
    public const string DemoProto = """
        syntax = "proto3";
        package demo;
        message Reading { int32 id = 1; string label = 2; }
        """;

    private static string PluginManifestJson(
        string id,
        string version,
        string kind = "protobuf-schemas",
        string name = "Demo Schemas") =>
        $$"""
        {
          "id": "{{id}}",
          "name": "{{name}}",
          "version": "{{version}}",
          "kind": "{{kind}}"
        }
        """;

    private static string SchemaManifestJson(string messageType) =>
        $$"""
        {
          "schemas": [
            {
              "files": [ "demo.proto" ],
              "topicPattern": "demo/+/reading",
              "messageType": "{{messageType}}"
            }
          ]
        }
        """;

    public static MemoryStream SchemaPackage(
        string id = "demo",
        string version = "1.0.0",
        string messageType = "demo.Reading",
        int paddingBytes = 0,
        string? comment = null)
    {
        var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, PluginManifestValidator.FileName, PluginManifestJson(id, version));
            Write(zip, ProtobufSchemaFolderLoader.ManifestFileName, SchemaManifestJson(messageType));

            var proto = paddingBytes > 0
                ? DemoProto + "\n// " + Convert.ToBase64String(RandomNumberGenerator.GetBytes(paddingBytes))
                : DemoProto;

            Write(zip, "demo.proto", proto);

            if (comment is not null)
            {
                zip.Comment = comment;
            }
        }

        buffer.Position = 0;
        return buffer;
    }

    public static void WriteSchemaFilesToDisk(string root, string id = "demo", string version = "1.0.0")
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, PluginManifestValidator.FileName), PluginManifestJson(id, version));
        File.WriteAllText(
            Path.Combine(root, ProtobufSchemaFolderLoader.ManifestFileName), SchemaManifestJson("demo.Reading"));
        File.WriteAllText(Path.Combine(root, "demo.proto"), DemoProto);
    }

    public static MemoryStream SchemaPackageWithInconsistentStoredMetadata(
        int realPaddingBytes,
        bool matchTruncatedChecksum = false)
    {
        var buffer = new MemoryStream();
        var padding = RandomNumberGenerator.GetBytes(realPaddingBytes);

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, PluginManifestValidator.FileName, PluginManifestJson("demo", "1.0.0"));
            Write(zip, ProtobufSchemaFolderLoader.ManifestFileName, SchemaManifestJson("demo.Reading"));
            Write(zip, "demo.proto", DemoProto);

            using var entry = zip.CreateEntry("padding.txt", CompressionLevel.NoCompression).Open();
            entry.Write(padding);
        }

        var bytes = buffer.ToArray();
        var offset = FindCentralDirectoryEntry(bytes, "padding.txt");
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 24), 1);

        if (matchTruncatedChecksum)
        {
            var crc = new Crc32();
            crc.Append(padding.AsSpan(0, 1));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 16), crc.GetCurrentHashAsUInt32());
        }

        return new MemoryStream(bytes);
    }

    public static MemoryStream SchemaPackageWithMixedCompression()
    {
        var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, PluginManifestValidator.FileName, PluginManifestJson("demo", "1.0.0"));
            Write(zip, ProtobufSchemaFolderLoader.ManifestFileName, SchemaManifestJson("demo.Reading"));

            using var writer = new StreamWriter(
                zip.CreateEntry("demo.proto", CompressionLevel.NoCompression).Open(), Encoding.UTF8);
            writer.Write(DemoProto);
        }

        buffer.Position = 0;
        return buffer;
    }

    public static MemoryStream SchemaPackageWithZip64StoredMetadata(bool inconsistentSizes = false)
    {
        using var source = SchemaPackageWithMixedCompression();

        return new MemoryStream(ToZip64(source.ToArray(), "demo.proto", inconsistentSizes));
    }

    public static MemoryStream SchemaPackageWithSizeOnlyZip64StoredMetadata(
        bool disagreeingClassicCount = false)
    {
        using var source = SchemaPackageWithMixedCompression();
        var bytes = ToZip64(
            source.ToArray(), "demo.proto", inconsistentSizes: false, sizeOnlySentinel: true);

        if (disagreeingClassicCount)
        {
            var endOfCentralDirectory = FindEndOfCentralDirectory(bytes);
            var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(
                bytes.AsSpan(endOfCentralDirectory + 10));
            var understatedCount = (ushort)(entryCount - 1);

            BinaryPrimitives.WriteUInt16LittleEndian(
                bytes.AsSpan(endOfCentralDirectory + 8), understatedCount);
            BinaryPrimitives.WriteUInt16LittleEndian(
                bytes.AsSpan(endOfCentralDirectory + 10), understatedCount);
        }

        return new MemoryStream(bytes);
    }

    public static MemoryStream SchemaPackageWithUnresolvedZip64SizeSentinel()
    {
        using var source = SchemaPackageWithMixedCompression();
        var bytes = source.ToArray();
        var offset = FindCentralDirectoryEntry(bytes, "demo.proto");

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 20), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 24), uint.MaxValue);

        return new MemoryStream(bytes);
    }

    public static MemoryStream SchemaPackageWithUnderstatedEntryCount()
    {
        using var source = SchemaPackageWithMixedCompression();
        var bytes = source.ToArray();
        var endOfCentralDirectory = FindEndOfCentralDirectory(bytes);
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(endOfCentralDirectory + 10));
        var understatedCount = (ushort)(entryCount - 1);

        BinaryPrimitives.WriteUInt16LittleEndian(
            bytes.AsSpan(endOfCentralDirectory + 8), understatedCount);
        BinaryPrimitives.WriteUInt16LittleEndian(
            bytes.AsSpan(endOfCentralDirectory + 10), understatedCount);

        return new MemoryStream(bytes);
    }

    public static MemoryStream SchemaPackageWithCentralDirectoryDigitalSignature()
    {
        using var source = SchemaPackageWithMixedCompression();
        var bytes = source.ToArray();
        var endOfCentralDirectory = FindEndOfCentralDirectory(bytes);
        byte[] signature = [0x50, 0x4B, 0x05, 0x05, 0x00, 0x00];
        var output = new byte[bytes.Length + signature.Length];

        bytes.AsSpan(0, endOfCentralDirectory).CopyTo(output);
        signature.CopyTo(output.AsSpan(endOfCentralDirectory));
        bytes.AsSpan(endOfCentralDirectory).CopyTo(output.AsSpan(endOfCentralDirectory + signature.Length));

        var centralDirectorySize =
            BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(endOfCentralDirectory + 12));
        BinaryPrimitives.WriteUInt32LittleEndian(
            output.AsSpan(endOfCentralDirectory + signature.Length + 12),
            centralDirectorySize + (uint)signature.Length);

        return new MemoryStream(output);
    }

    public static MemoryStream SchemaPackageWithCorruptedEntryChecksum()
    {
        var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, PluginManifestValidator.FileName, PluginManifestJson("demo", "1.0.0"));
            Write(zip, ProtobufSchemaFolderLoader.ManifestFileName, SchemaManifestJson("demo.Reading"));

            var entry = zip.CreateEntry("demo.proto", CompressionLevel.NoCompression);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(DemoProto);
        }

        var bytes = buffer.ToArray();
        PatchCentralDirectoryCrc(bytes, "demo.proto");

        return new MemoryStream(bytes);
    }

    public static MemoryStream AssemblyPackage(string id, string dllSourcePath, string version = "1.0.0")
    {
        var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(PluginManifestValidator.FileName).Open(), Encoding.UTF8))
            {
                writer.Write(
                    $$"""
                    { "id": "{{id}}", "name": "Demo Binary", "version": "{{version}}", "kind": "assembly" }
                    """);
            }

            zip.CreateEntryFromFile(dllSourcePath, id + ".dll");
        }

        buffer.Position = 0;
        return buffer;
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), Encoding.UTF8);
        writer.Write(content);
    }

    private static byte[] ToZip64(
        byte[] zipBytes, string entryName, bool inconsistentSizes, bool sizeOnlySentinel = false)
    {
        var endOfCentralDirectory = FindEndOfCentralDirectory(zipBytes);
        var centralDirectoryOffset =
            (int)BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(endOfCentralDirectory + 16));
        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(endOfCentralDirectory + 10));
        var targetOffset = FindCentralDirectoryEntry(zipBytes, entryName);

        using var centralDirectory = new MemoryStream();
        var offset = centralDirectoryOffset;

        while (offset < endOfCentralDirectory)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(offset + 28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(offset + 30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(offset + 32));

            if (offset == targetOffset)
            {
                WriteZip64CentralRecord(
                    zipBytes, offset, nameLength, extraLength, commentLength, inconsistentSizes, centralDirectory);
            }
            else
            {
                centralDirectory.Write(zipBytes, offset, 46 + nameLength + extraLength + commentLength);
            }

            offset += 46 + nameLength + extraLength + commentLength;
        }

        using var output = new MemoryStream();
        output.Write(zipBytes, 0, centralDirectoryOffset);
        centralDirectory.WriteTo(output);
        var zip64RecordOffset = output.Position;

        Span<byte> record = stackalloc byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(record, 0x0606_4B50);
        BinaryPrimitives.WriteUInt64LittleEndian(record[4..], 44);
        BinaryPrimitives.WriteUInt16LittleEndian(record[12..], 45);
        BinaryPrimitives.WriteUInt16LittleEndian(record[14..], 45);
        BinaryPrimitives.WriteUInt64LittleEndian(record[24..], entryCount);
        BinaryPrimitives.WriteUInt64LittleEndian(record[32..], entryCount);
        BinaryPrimitives.WriteUInt64LittleEndian(record[40..], (ulong)centralDirectory.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(record[48..], (ulong)centralDirectoryOffset);
        output.Write(record);

        Span<byte> locator = stackalloc byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, 0x0706_4B50);
        BinaryPrimitives.WriteUInt64LittleEndian(locator[8..], (ulong)zip64RecordOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(locator[16..], 1);
        output.Write(locator);

        Span<byte> endOfCentralDirectoryRecord = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(endOfCentralDirectoryRecord, 0x0605_4B50);

        if (sizeOnlySentinel)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(endOfCentralDirectoryRecord[8..], entryCount);
            BinaryPrimitives.WriteUInt16LittleEndian(endOfCentralDirectoryRecord[10..], entryCount);
            BinaryPrimitives.WriteUInt32LittleEndian(endOfCentralDirectoryRecord[12..], uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(
                endOfCentralDirectoryRecord[16..], (uint)centralDirectoryOffset);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(endOfCentralDirectoryRecord[8..], ushort.MaxValue);
            BinaryPrimitives.WriteUInt16LittleEndian(endOfCentralDirectoryRecord[10..], ushort.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(endOfCentralDirectoryRecord[12..], uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(endOfCentralDirectoryRecord[16..], uint.MaxValue);
        }

        output.Write(endOfCentralDirectoryRecord);

        return output.ToArray();
    }

    private static void WriteZip64CentralRecord(
        byte[] zipBytes,
        int offset,
        int nameLength,
        int extraLength,
        int commentLength,
        bool inconsistentSizes,
        Stream destination)
    {
        var fixedHeader = zipBytes.AsSpan(offset, 46).ToArray();
        var compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(20));
        var uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(24));

        BinaryPrimitives.WriteUInt32LittleEndian(fixedHeader.AsSpan(20), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedHeader.AsSpan(24), uint.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(fixedHeader.AsSpan(6), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(fixedHeader.AsSpan(30), (ushort)(extraLength + 20));

        destination.Write(fixedHeader);
        destination.Write(zipBytes, offset + 46, nameLength);
        destination.Write(zipBytes, offset + 46 + nameLength, extraLength);

        Span<byte> zip64Extra = stackalloc byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(zip64Extra, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(zip64Extra[2..], 16);
        BinaryPrimitives.WriteUInt64LittleEndian(
            zip64Extra[4..], inconsistentSizes ? (ulong)uncompressedSize + 1 : uncompressedSize);
        BinaryPrimitives.WriteUInt64LittleEndian(zip64Extra[12..], compressedSize);
        destination.Write(zip64Extra);

        destination.Write(zipBytes, offset + 46 + nameLength + extraLength, commentLength);
    }

    private static int FindEndOfCentralDirectory(byte[] zipBytes)
    {
        for (var i = zipBytes.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i)) == 0x0605_4B50)
            {
                return i;
            }
        }

        throw new InvalidOperationException("End of central directory not found.");
    }

    private static void PatchCentralDirectoryCrc(byte[] zipBytes, string entryName)
    {
        var offset = FindCentralDirectoryEntry(zipBytes, entryName) + 16;
        var crc = BitConverter.ToUInt32(zipBytes, offset);
        BitConverter.GetBytes(crc ^ 0xFFFF_FFFFu).CopyTo(zipBytes, offset);
    }

    private static int FindCentralDirectoryEntry(byte[] zipBytes, string entryName)
    {
        var nameBytes = Encoding.UTF8.GetBytes(entryName);

        for (var i = 0; i + 46 <= zipBytes.Length; i++)
        {
            if (zipBytes[i] != 0x50 || zipBytes[i + 1] != 0x4B
                || zipBytes[i + 2] != 0x01 || zipBytes[i + 3] != 0x02)
            {
                continue;
            }

            var nameLength = BitConverter.ToUInt16(zipBytes, i + 28);

            if (nameLength == nameBytes.Length
                && zipBytes.AsSpan(i + 46, nameLength).SequenceEqual(nameBytes))
            {
                return i;
            }
        }

        throw new InvalidOperationException($"Central directory entry for '{entryName}' not found.");
    }
}
