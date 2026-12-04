using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;

namespace TeleDisco.Core.WebDav;

public sealed record WebDavResourceInfo(
    string Path,
    bool IsCollection,
    long ContentLength,
    string ContentType,
    DateTime CreatedUtc,
    DateTime ModifiedUtc,
    string ETag,
    long? QuotaUsedBytes = null,
    long? QuotaAvailableBytes = null);

public static class WebDavXmlBuilder
{
    private static readonly XNamespace Dav = "DAV:";

    public static WebDavResourceInfo FromFolder(
        VirtualFolder folder,
        long? quotaUsedBytes = null,
        long? quotaAvailableBytes = null) => new(
        Path: folder.Path,
        IsCollection: true,
        ContentLength: 0,
        ContentType: "httpd/unix-directory",
        CreatedUtc: folder.CreatedUtc,
        ModifiedUtc: folder.ModifiedUtc,
        ETag: $"\"dir-{folder.ModifiedUtc.Ticks}\"",
        QuotaUsedBytes: quotaUsedBytes,
        QuotaAvailableBytes: quotaAvailableBytes);

    public static WebDavResourceInfo FromFile(VirtualFile file) => new(
        Path: file.Path,
        IsCollection: false,
        ContentLength: file.Size,
        ContentType: string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
        CreatedUtc: file.CreatedUtc,
        ModifiedUtc: file.ModifiedUtc,
        ETag: $"\"{file.ETag}\"");

    public static string EncodeHref(string normalizedPath, bool isCollection)
    {
        if (normalizedPath == "/")
        {
            return "/";
        }

        var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var encoded = "/" + string.Join('/', segments.Select(Uri.EscapeDataString));
        return isCollection ? encoded + "/" : encoded;
    }

    public static string BuildPropFindResponse(IEnumerable<WebDavResourceInfo> resources)
    {
        var multistatus = new XElement(Dav + "multistatus",
            new XAttribute(XNamespace.Xmlns + "D", Dav.NamespaceName));

        foreach (var res in resources)
        {
            var href = EncodeHref(res.Path, res.IsCollection);
            var displayName = res.Path == "/" ? string.Empty : IndexRepository.GetName(res.Path);

            var prop = new XElement(Dav + "prop",
                new XElement(Dav + "displayname", displayName),
                new XElement(Dav + "creationdate", res.CreatedUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                new XElement(Dav + "getlastmodified", res.ModifiedUtc.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture)),
                new XElement(Dav + "getetag", res.ETag));

            if (res.IsCollection)
            {
                prop.Add(new XElement(Dav + "resourcetype", new XElement(Dav + "collection")));
                if (res.QuotaUsedBytes.HasValue && res.QuotaAvailableBytes.HasValue)
                {
                    prop.Add(new XElement(Dav + "quota-used-bytes", res.QuotaUsedBytes.Value.ToString(CultureInfo.InvariantCulture)));
                    prop.Add(new XElement(Dav + "quota-available-bytes", res.QuotaAvailableBytes.Value.ToString(CultureInfo.InvariantCulture)));
                }
            }
            else
            {
                prop.Add(new XElement(Dav + "resourcetype"));
                prop.Add(new XElement(Dav + "getcontentlength", res.ContentLength.ToString(CultureInfo.InvariantCulture)));
                prop.Add(new XElement(Dav + "getcontenttype", res.ContentType));
            }

            var responseEl = new XElement(Dav + "response",
                new XElement(Dav + "href", href),
                new XElement(Dav + "propstat",
                    prop,
                    new XElement(Dav + "status", "HTTP/1.1 200 OK")));

            multistatus.Add(responseEl);
        }

        return SerializeDocument(new XDocument(new XDeclaration("1.0", "utf-8", null), multistatus));
    }

    public static string BuildLockResponse(string lockToken, string owner = "teledisco", int timeoutSeconds = 3600)
    {
        var prop = new XElement(Dav + "prop",
            new XAttribute(XNamespace.Xmlns + "D", Dav.NamespaceName),
            new XElement(Dav + "lockdiscovery",
                new XElement(Dav + "activelock",
                    new XElement(Dav + "locktype", new XElement(Dav + "write")),
                    new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")),
                    new XElement(Dav + "depth", "0"),
                    new XElement(Dav + "owner", owner),
                    new XElement(Dav + "timeout", $"Second-{timeoutSeconds}"),
                    new XElement(Dav + "locktoken",
                        new XElement(Dav + "href", $"opaquelocktoken:{lockToken}")))));

        return SerializeDocument(new XDocument(new XDeclaration("1.0", "utf-8", null), prop));
    }

    public static string BuildPropPatchResponse(string normalizedPath, bool isCollection)
    {
        var href = EncodeHref(normalizedPath, isCollection);
        var multistatus = new XElement(Dav + "multistatus",
            new XAttribute(XNamespace.Xmlns + "D", Dav.NamespaceName),
            new XElement(Dav + "response",
                new XElement(Dav + "href", href),
                new XElement(Dav + "propstat",
                    new XElement(Dav + "prop"),
                    new XElement(Dav + "status", "HTTP/1.1 200 OK"))));

        return SerializeDocument(new XDocument(new XDeclaration("1.0", "utf-8", null), multistatus));
    }

    private static string SerializeDocument(XDocument doc)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false,
            OmitXmlDeclaration = false
        };

        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, settings))
        {
            doc.Save(writer);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
