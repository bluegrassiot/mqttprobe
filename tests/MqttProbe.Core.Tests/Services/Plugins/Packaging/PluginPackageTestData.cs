using System.IO.Compression;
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
        int paddingBytes = 0)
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

    public static MemoryStream SchemaPackageWithFalsifiedPaddingLength(int realPaddingBytes)
    {
        var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, PluginManifestValidator.FileName, PluginManifestJson("demo", "1.0.0"));
            Write(zip, ProtobufSchemaFolderLoader.ManifestFileName, SchemaManifestJson("demo.Reading"));
            Write(zip, "demo.proto", DemoProto);

            var entry = zip.CreateEntry("padding.txt", CompressionLevel.NoCompression);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(Convert.ToBase64String(RandomNumberGenerator.GetBytes(realPaddingBytes)));
        }

        var bytes = buffer.ToArray();
        PatchCentralDirectoryUncompressedSize(bytes, "padding.txt", declaredSize: 1);

        return new MemoryStream(bytes);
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

    private static void PatchCentralDirectoryUncompressedSize(byte[] zipBytes, string entryName, uint declaredSize)
    {
        var offset = FindCentralDirectoryEntry(zipBytes, entryName) + 24;
        BitConverter.GetBytes(declaredSize).CopyTo(zipBytes, offset);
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
