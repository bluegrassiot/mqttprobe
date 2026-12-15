using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace MqttProbe.Core.Services.Plugins.Packaging;

internal static class PluginArchiveCentralDirectory
{
    private const uint EndOfCentralDirectorySignature = 0x0605_4B50;
    private const uint Zip64EndOfCentralDirectoryLocatorSignature = 0x0706_4B50;
    private const uint Zip64EndOfCentralDirectorySignature = 0x0606_4B50;
    private const uint CentralDirectoryHeaderSignature = 0x0201_4B50;

    private const int EndOfCentralDirectorySize = 22;
    private const int Zip64LocatorSize = 20;
    private const int Zip64RecordSize = 56;
    private const int CentralDirectoryHeaderSize = 46;

    private const ushort Mask16 = ushort.MaxValue;
    private const uint Mask32 = uint.MaxValue;
    private const ushort StoredCompressionMethod = 0;
    private const ushort EncryptedFlag = 1;

    public static PluginValidationResult ValidateStoredEntryMetadata(
        Stream stream,
        ZipArchive archive,
        int maxEntries,
        CancellationToken ct)
    {
        var layout = ReadLayout(stream);

        if (layout.EntryCount > maxEntries)
        {
            return PluginValidationResult.Fail(
                $"Package contains {layout.EntryCount} entries, exceeding the limit of {maxEntries}.");
        }

        var headers = ReadCentralDirectory(stream, layout, ct);

        // Entries is materialized only after the central directory has been walked and its
        // declared extent and entry count have been validated.
        var entries = archive.Entries;

        if (entries.Count != headers.Count)
        {
            throw new InvalidDataException("The zip central directory does not match its footer.");
        }

        for (var index = 0; index < headers.Count; index++)
        {
            var header = headers[index];
            var entry = entries[index];

            VerifyResolvedSize(header.CompressedSize, entry.CompressedLength);
            VerifyResolvedSize(header.UncompressedSize, entry.Length);
            ThrowIfUnresolved(header.CompressedSize, entry.CompressedLength);
            ThrowIfUnresolved(header.UncompressedSize, entry.Length);

            if (header.CompressionMethod != StoredCompressionMethod || (header.Flags & EncryptedFlag) != 0)
            {
                continue;
            }

            if (entry.CompressedLength != entry.Length)
            {
                return PluginValidationResult.Fail(
                    $"Package entry '{entry.FullName}' has inconsistent stored metadata: compressed size " +
                    $"{entry.CompressedLength} does not match uncompressed size {entry.Length}.");
            }
        }

        return PluginValidationResult.Success;
    }

    private static List<CentralDirectoryHeader> ReadCentralDirectory(
        Stream stream, ArchiveLayout layout, CancellationToken ct)
    {
        var headers = new List<CentralDirectoryHeader>((int)layout.EntryCount);
        long offset = layout.CentralDirectoryOffset;
        long end = layout.CentralDirectoryOffset + layout.CentralDirectorySize;

        for (long index = 0; index < layout.EntryCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            headers.Add(ReadHeader(stream, ref offset, end));
        }

        if (offset > end)
        {
            throw new InvalidDataException("The zip central directory size does not match its records.");
        }

        if (end - offset >= sizeof(uint))
        {
            Span<byte> next = stackalloc byte[sizeof(uint)];
            ReadAt(stream, offset, next);

            if (BinaryPrimitives.ReadUInt32LittleEndian(next) == CentralDirectoryHeaderSignature)
            {
                throw new InvalidDataException("The zip central directory contains more records than its footer declares.");
            }
        }

        if (end + sizeof(uint) <= layout.FooterStart)
        {
            Span<byte> next = stackalloc byte[sizeof(uint)];
            ReadAt(stream, end, next);

            if (BinaryPrimitives.ReadUInt32LittleEndian(next) == CentralDirectoryHeaderSignature)
            {
                throw new InvalidDataException("The zip central directory contains more records than its footer declares.");
            }
        }

        return headers;
    }

    private static ArchiveLayout ReadLayout(Stream stream)
    {
        long length = stream.Length;

        if (length < EndOfCentralDirectorySize)
        {
            throw new InvalidDataException("The zip end of central directory record is missing.");
        }

        long endOfCentralDirectory = FindEndOfCentralDirectory(stream, length);
        Span<byte> record = stackalloc byte[EndOfCentralDirectorySize];
        ReadAt(stream, endOfCentralDirectory, record);

        ushort disk = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        ushort centralDirectoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        ushort entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
        ushort entryCount = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
        uint centralDirectorySize = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        uint centralDirectoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(record[20..]);

        if (endOfCentralDirectory + EndOfCentralDirectorySize + commentLength > length)
        {
            throw new InvalidDataException("The zip end of central directory record is truncated.");
        }

        if (disk != centralDirectoryDisk || entriesOnDisk != entryCount)
        {
            throw new InvalidDataException("Split or spanned zip archives are not supported.");
        }

        long count = entryCount;
        long offset = centralDirectoryOffset;
        long size = centralDirectorySize;
        long footerStart = endOfCentralDirectory;

        if ((disk == Mask16 || centralDirectoryOffset == Mask32
                || centralDirectorySize == Mask32 || entryCount == Mask16)
            && TryReadZip64Layout(stream, endOfCentralDirectory, length, out var zip64))
        {
            EnsureZip64Agrees(
                disk, centralDirectoryDisk, entriesOnDisk, entryCount,
                centralDirectorySize, centralDirectoryOffset, zip64);

            count = zip64.EntryCount;
            offset = zip64.CentralDirectoryOffset;
            size = zip64.CentralDirectorySize;
            footerStart = zip64.FooterStart;
        }

        if (offset < 0 || size < 0 || offset > length || size > length || offset > length - size)
        {
            throw new InvalidDataException("The zip central directory is outside the archive.");
        }

        if (offset + size > footerStart)
        {
            throw new InvalidDataException("The zip central directory overlaps the archive footer.");
        }

        return new ArchiveLayout(count, offset, size, footerStart);
    }

    private static void EnsureZip64Agrees(
        ushort disk,
        ushort centralDirectoryDisk,
        ushort entriesOnDisk,
        ushort entryCount,
        uint centralDirectorySize,
        uint centralDirectoryOffset,
        Zip64Layout zip64)
    {
        if ((disk != Mask16 && disk != zip64.Disk)
            || (centralDirectoryDisk != Mask16 && centralDirectoryDisk != zip64.CentralDirectoryDisk)
            || (entriesOnDisk != Mask16 && entriesOnDisk != zip64.EntriesOnDisk)
            || (entryCount != Mask16 && entryCount != zip64.EntryCount)
            || (centralDirectorySize != Mask32 && centralDirectorySize != zip64.CentralDirectorySize)
            || (centralDirectoryOffset != Mask32 && centralDirectoryOffset != zip64.CentralDirectoryOffset))
        {
            throw new InvalidDataException(
                "The zip64 central directory does not match the classic footer.");
        }
    }

    private static bool TryReadZip64Layout(
        Stream stream, long endOfCentralDirectory, long length, out Zip64Layout layout)
    {
        layout = default;

        if (endOfCentralDirectory < Zip64LocatorSize)
        {
            return false;
        }

        Span<byte> locator = stackalloc byte[Zip64LocatorSize];
        ReadAt(stream, endOfCentralDirectory - Zip64LocatorSize, locator);

        if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != Zip64EndOfCentralDirectoryLocatorSignature)
        {
            return false;
        }

        ulong recordOffsetValue = BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]);

        if (recordOffsetValue > long.MaxValue)
        {
            throw new InvalidDataException("The zip64 end of central directory offset is too large.");
        }

        long recordOffset = (long)recordOffsetValue;

        if (recordOffset < 0 || recordOffset > length - Zip64RecordSize)
        {
            throw new InvalidDataException("The zip64 end of central directory record is outside the archive.");
        }

        layout = ReadZip64Record(stream, recordOffset, endOfCentralDirectory);
        return true;
    }

    private static Zip64Layout ReadZip64Record(
        Stream stream, long recordOffset, long endOfCentralDirectory)
    {
        Span<byte> record = stackalloc byte[Zip64RecordSize];
        ReadAt(stream, recordOffset, record);

        if (BinaryPrimitives.ReadUInt32LittleEndian(record) != Zip64EndOfCentralDirectorySignature)
        {
            throw new InvalidDataException("The zip64 end of central directory record is malformed.");
        }

        uint disk = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        uint centralDirectoryDisk = BinaryPrimitives.ReadUInt32LittleEndian(record[20..]);
        ulong entriesOnDisk = BinaryPrimitives.ReadUInt64LittleEndian(record[24..]);
        ulong entryCount = BinaryPrimitives.ReadUInt64LittleEndian(record[32..]);
        ulong centralDirectorySize = BinaryPrimitives.ReadUInt64LittleEndian(record[40..]);
        ulong centralDirectoryOffset = BinaryPrimitives.ReadUInt64LittleEndian(record[48..]);
        ulong recordSize = BinaryPrimitives.ReadUInt64LittleEndian(record[4..]);

        if (entryCount > long.MaxValue || entriesOnDisk > long.MaxValue
            || centralDirectorySize > long.MaxValue || centralDirectoryOffset > long.MaxValue)
        {
            throw new InvalidDataException("The zip64 central directory metadata is too large.");
        }

        if (entryCount != entriesOnDisk)
        {
            throw new InvalidDataException("Split or spanned zip64 archives are not supported.");
        }

        if (recordSize < Zip64RecordSize - 12)
        {
            throw new InvalidDataException("The zip64 end of central directory record size is invalid.");
        }

        long locatorStart = endOfCentralDirectory - Zip64LocatorSize;

        if (locatorStart - recordOffset < Zip64RecordSize)
        {
            throw new InvalidDataException("The zip64 end of central directory record overlaps the archive footer.");
        }

        long maximumRecordSize = locatorStart - recordOffset - 12;

        if (recordSize > (ulong)maximumRecordSize)
        {
            throw new InvalidDataException("The zip64 end of central directory record overlaps the archive footer.");
        }

        return new Zip64Layout(
            disk,
            centralDirectoryDisk,
            (long)entriesOnDisk,
            (long)entryCount,
            (long)centralDirectorySize,
            (long)centralDirectoryOffset,
            recordOffset);
    }

    private static long FindEndOfCentralDirectory(Stream stream, long length)
    {
        int tailLength = (int)Math.Min(length, EndOfCentralDirectorySize + Mask16);
        var tail = new byte[tailLength];
        ReadAt(stream, length - tailLength, tail);

        for (var index = tailLength - EndOfCentralDirectorySize; index >= 0; index--)
        {
            var candidate = tail.AsSpan(index);

            if (BinaryPrimitives.ReadUInt32LittleEndian(candidate) != EndOfCentralDirectorySignature)
            {
                continue;
            }

            ushort commentLength = BinaryPrimitives.ReadUInt16LittleEndian(candidate[20..]);

            if (index + EndOfCentralDirectorySize + commentLength > tailLength)
            {
                throw new InvalidDataException("The zip end of central directory record is truncated.");
            }

            return length - tailLength + index;
        }

        throw new InvalidDataException("The zip end of central directory record is missing.");
    }

    private static CentralDirectoryHeader ReadHeader(Stream stream, ref long offset, long limit)
    {
        if (offset < 0 || limit - offset < CentralDirectoryHeaderSize)
        {
            throw new InvalidDataException("The zip central directory is truncated.");
        }

        Span<byte> fixedHeader = stackalloc byte[CentralDirectoryHeaderSize];
        ReadAt(stream, offset, fixedHeader);

        if (BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader) != CentralDirectoryHeaderSignature)
        {
            throw new InvalidDataException("The zip central directory is malformed.");
        }

        var header = new CentralDirectoryHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[10..]),
            BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader[24..]),
            BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[28..]),
            BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[30..]),
            BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader[32..]));

        int dynamicLength = header.FilenameLength + header.ExtraFieldLength + header.CommentLength;

        if (CentralDirectoryHeaderSize + (long)dynamicLength > limit - offset)
        {
            throw new InvalidDataException("The zip central directory is truncated.");
        }

        offset += CentralDirectoryHeaderSize + dynamicLength;
        return header;
    }

    private static void VerifyResolvedSize(uint declared, long resolved)
    {
        if (declared != Mask32 && resolved != declared)
        {
            throw new InvalidDataException("The zip central directory does not match its footer.");
        }
    }

    private static void ThrowIfUnresolved(uint declared, long resolved)
    {
        if (declared == Mask32 && resolved == Mask32)
        {
            throw new InvalidDataException("The zip central directory contains an unresolved zip64 size.");
        }
    }

    private static void ReadAt(Stream stream, long offset, Span<byte> buffer)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(buffer);
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct ArchiveLayout(
        long EntryCount,
        long CentralDirectoryOffset,
        long CentralDirectorySize,
        long FooterStart);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Zip64Layout(
        uint Disk,
        uint CentralDirectoryDisk,
        long EntriesOnDisk,
        long EntryCount,
        long CentralDirectorySize,
        long CentralDirectoryOffset,
        long FooterStart);

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct CentralDirectoryHeader(
        ushort Flags,
        ushort CompressionMethod,
        uint CompressedSize,
        uint UncompressedSize,
        ushort FilenameLength,
        ushort ExtraFieldLength,
        ushort CommentLength);
}
