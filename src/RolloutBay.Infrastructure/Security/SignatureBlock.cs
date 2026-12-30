using System.Buffers.Binary;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Looks for data behind the signature of a program file. The signature does not cover that place, and Windows accepts
/// any content there by default, so somebody else can change such a file without breaking the signature.
/// It does not look into the unprotected fields inside the signature itself.
/// </summary>
public static class SignatureBlock
{
    private const int EntryHeaderSize = 8;
    private const int PkcsSignedData = 2;
    private const int MaxBlockSize = 16 * 1024 * 1024;

    /// <summary>A program file whose structure cannot be read counts as changed.</summary>
    public static bool HasDataAfterSignature(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> start = stackalloc byte[2];
        if (file.ReadAtLeast(start, 2, throwOnEndOfStream: false) < 2 || !start.SequenceEqual("MZ"u8))
        {
            // MSI and MSIX files have no such block.
            return false;
        }

        try
        {
            return HasDataInBlock(ReadBlock(file));
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            return true;
        }
    }

    private static byte[] ReadBlock(FileStream file)
    {
        var header = ReadUInt32(file, 0x3C);
        if (ReadUInt32(file, header) != 0x4550)
        {
            throw new InvalidDataException("No PE header.");
        }

        var optionalHeader = header + 24L;
        var directory = optionalHeader + (ReadUInt32(file, optionalHeader) & 0xFFFF) switch
        {
            0x10B => 128,
            0x20B => 144,
            _ => throw new InvalidDataException("Unknown PE format.")
        };
        long offset = ReadUInt32(file, directory);
        long size = ReadUInt32(file, directory + 4);
        if (offset + size > file.Length || size > MaxBlockSize)
        {
            throw new InvalidDataException("The signature block is outside the file.");
        }

        var block = new byte[size];
        file.Position = offset;
        file.ReadExactly(block);
        return block;
    }

    private static bool HasDataInBlock(ReadOnlySpan<byte> block)
    {
        if (block.IsEmpty)
        {
            return false;
        }

        if (block.Length < EntryHeaderSize)
        {
            throw new InvalidDataException("Damaged signature entry.");
        }

        var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(block));
        if (length < EntryHeaderSize || length > block.Length || BinaryPrimitives.ReadUInt16LittleEndian(block[6..]) != PkcsSignedData)
        {
            throw new InvalidDataException("Damaged signature entry.");
        }

        // Windows only checks the first entry, so a further one counts as foreign data as well.
        return block[(EntryHeaderSize + SignatureLength(block[EntryHeaderSize..length]))..].ContainsAnyExcept((byte)0);
    }

    /// <summary>The length that the signature gives for itself in its first bytes (DER).</summary>
    private static int SignatureLength(ReadOnlySpan<byte> content)
    {
        if (content.Length < 2 || content[0] != 0x30)
        {
            throw new InvalidDataException("No signature.");
        }

        var lengthBytes = content[1] < 0x80 ? 0 : content[1] - 0x80;
        if (content[1] == 0x80 || lengthBytes > 4 || content.Length < 2 + lengthBytes)
        {
            throw new InvalidDataException("Damaged signature.");
        }

        long length = lengthBytes == 0 ? content[1] : 0;
        foreach (var value in content.Slice(2, lengthBytes))
        {
            length = (length << 8) | value;
        }

        return 2 + lengthBytes + length <= content.Length
            ? (int)(2 + lengthBytes + length)
            : throw new InvalidDataException("Damaged signature.");
    }

    private static uint ReadUInt32(FileStream file, long position)
    {
        Span<byte> value = stackalloc byte[4];
        file.Position = position;
        file.ReadExactly(value);
        return BinaryPrimitives.ReadUInt32LittleEndian(value);
    }
}
