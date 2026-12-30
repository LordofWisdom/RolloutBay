using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using RolloutBay.Infrastructure.Detection;

namespace RolloutBay.Infrastructure.Sources;

public sealed record AppxComponent(string Name, string Family, string? MinVersion);

/// <summary>
/// Reads the package family from an MSIX file. Windows knows an installed MSIX only by this name;
/// the file name or display name often differs from it.
/// </summary>
public static class AppxManifestReader
{
    private const long MaxManifestBytes = 4 * 1024 * 1024;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxManifestBytes
    };

    /// <summary>The components that Windows must have before the app can start.</summary>
    public static IReadOnlyList<AppxComponent> ReadComponents(Stream manifest)
    {
        var components = new List<AppxComponent>();
        using var xml = XmlReader.Create(manifest, Settings);
        while (xml.Read())
        {
            if (xml.NodeType == XmlNodeType.Element
                && xml.LocalName == "PackageDependency"
                && xml.GetAttribute("Name") is { Length: > 0 } name
                && xml.GetAttribute("Publisher") is { Length: > 0 } publisher
                && !Enumerable.Range(0, xml.AttributeCount).Any(i =>
                {
                    xml.MoveToAttribute(i);
                    var isOptional = xml.LocalName == "Optional" && xml.Value is ("true" or "1");
                    xml.MoveToElement();
                    return isOptional;
                }))
            {
                components.Add(new AppxComponent(name, $"{name}_{PublisherId(publisher)}", xml.GetAttribute("MinVersion")));
            }
        }

        return components;
    }

    /// <returns>Null when the file is damaged or has no usable identity.</returns>
    public static string? TryReadFamily(string packagePath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(packagePath);
            var entry = zip.GetEntry("AppxManifest.xml") ?? zip.GetEntry("AppxMetadata/AppxBundleManifest.xml");
            if (entry is null || entry.Length > MaxManifestBytes)
            {
                return null;
            }

            using var stream = entry.Open();
            using var xml = XmlReader.Create(stream, Settings);
            while (xml.Read())
            {
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Identity")
                {
                    var family = $"{xml.GetAttribute("Name")}_{PublisherId(xml.GetAttribute("Publisher") ?? string.Empty)}";
                    return AppxPackageFinder.IsFamilyName(family) ? family : null;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Windows' own rule: the first 64 bits of the SHA-256 of the publisher, written with 13 characters.</summary>
    private static string PublisherId(string publisher)
    {
        const string alphabet = "0123456789abcdefghjkmnpqrstvwxyz";
        var hash = SHA256.HashData(Encoding.Unicode.GetBytes(publisher));
        var value = (UInt128)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hash) << 1;
        return string.Create(13, value, (text, bits) =>
        {
            for (var i = 0; i < text.Length; i++)
            {
                text[i] = alphabet[(int)(uint)((bits >> (60 - (5 * i))) & 31)];
            }
        });
    }
}
