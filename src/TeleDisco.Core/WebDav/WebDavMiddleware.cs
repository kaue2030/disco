using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using TeleDisco.Core.Config;
using TeleDisco.Core.Storage;

namespace TeleDisco.Core.WebDav;

public sealed class WebDavOptions
{
    public required string Username { get; init; }
    public required string Password { get; init; }
    public required string StagingDirectory { get; init; }
}

public sealed class WebDavMiddleware
{
    private readonly WebDavOptions _options;
    private readonly IndexRepository _indexRepository;
    private readonly ChunkedStreamService _chunkedStreamService;
    private readonly TransferQueue _transferQueue;
    private readonly ITeleDiscoLogger _logger;
    private readonly byte[] _expectedAuthHash;
    private readonly ConcurrentDictionary<string, string> _locks = new(StringComparer.OrdinalIgnoreCase);

    public WebDavMiddleware(
        WebDavOptions options,
        IndexRepository indexRepository,
        ChunkedStreamService chunkedStreamService,
        TransferQueue transferQueue,
        ITeleDiscoLogger? logger = null)
    {
        _options = options;
        _indexRepository = indexRepository;
        _chunkedStreamService = chunkedStreamService;
        _transferQueue = transferQueue;
        _logger = logger ?? new FileTeleDiscoLogger();

        Directory.CreateDirectory(_options.StagingDirectory);

        var expectedCredentials = $"{_options.Username}:{_options.Password}";
        _expectedAuthHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedCredentials));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 1. Rejeita qualquer requisição com cabeçalho Origin (bloqueio anti-CSRF / navegadores)
        if (context.Request.Headers.ContainsKey("Origin"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // 2. Validação estrita do Host (bloqueio anti-DNS rebinding)
        if (!IsAllowedHost(context.Request.Host))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // 3. Validação HTTP Basic Auth com comparação em tempo constante (FixedTimeEquals)
        if (!IsAuthorized(context.Request))
        {
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"TeleDisco\"";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var method = context.Request.Method.ToUpperInvariant();
        if (method == "OPTIONS")
        {
            HandleOptions(context);
            return;
        }

        string virtualPath;
        try
        {
            virtualPath = ResolveRequestPath(context);
        }
        catch (ArgumentException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var ct = context.RequestAborted;

        try
        {
            switch (method)
            {
                case "PROPFIND":
                    await HandlePropFindAsync(context, virtualPath, ct).ConfigureAwait(false);
                    break;
                case "GET":
                    await HandleGetOrHeadAsync(context, virtualPath, sendBody: true, ct).ConfigureAwait(false);
                    break;
                case "HEAD":
                    await HandleGetOrHeadAsync(context, virtualPath, sendBody: false, ct).ConfigureAwait(false);
                    break;
                case "PUT":
                    await HandlePutAsync(context, virtualPath, ct).ConfigureAwait(false);
                    break;
                case "MKCOL":
                    await HandleMkcolAsync(context, virtualPath, ct).ConfigureAwait(false);
                    break;
                case "MOVE":
                    await HandleMoveOrCopyAsync(context, virtualPath, isMove: true, ct).ConfigureAwait(false);
                    break;
                case "COPY":
                    await HandleMoveOrCopyAsync(context, virtualPath, isMove: false, ct).ConfigureAwait(false);
                    break;
                case "DELETE":
                    await HandleDeleteAsync(context, virtualPath, ct).ConfigureAwait(false);
                    break;
                case "LOCK":
                    await HandleLockAsync(context, virtualPath, ct).ConfigureAwait(false);
                    break;
                case "UNLOCK":
                    HandleUnlock(context, virtualPath);
                    break;
                case "PROPPATCH":
                    await HandlePropPatchAsync(context, virtualPath, ct).ConfigureAwait(false);
                    break;
                default:
                    context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Cliente desconectou
        }
        catch (Exception ex)
        {
            _logger.Error("WebDavMiddleware", $"Erro ao processar {method} '{virtualPath}'.", ex);
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            }
        }
    }

    private static bool IsAllowedHost(HostString host)
    {
        if (!host.HasValue)
        {
            return false;
        }

        var hostName = host.Host;
        return string.Equals(hostName, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostName, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(hostName, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAuthorized(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return false;
        }

        var raw = headerValues.ToString();
        if (!raw.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var encoded = raw["Basic ".Length..].Trim();
        if (string.IsNullOrEmpty(encoded))
        {
            return false;
        }

        byte[] decodedBytes;
        try
        {
            decodedBytes = Convert.FromBase64String(encoded);
        }
        catch (FormatException)
        {
            return false;
        }

        // Compara SHA-256 em tempo constante (evita vazamento de comprimento ou timing)
        var providedHash = SHA256.HashData(decodedBytes);
        return CryptographicOperations.FixedTimeEquals(providedHash, _expectedAuthHash);
    }

    private static string ResolveRequestPath(HttpContext context)
    {
        // Valida RawTarget (antes da decodificação do ASP.NET Core) contra traversal codificado (%2e%2e, %5c, %2f),
        // sem fazer double-decoding no Path.Value que já chega decodificado uma única vez pelo servidor HTTP.
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!string.IsNullOrEmpty(rawTarget))
        {
            var rawPathOnly = StripQueryAndFragment(rawTarget);
            ValidateEncodedPathSegments(rawPathOnly);
        }

        var decodedPath = context.Request.Path.Value ?? "/";
        return IndexRepository.NormalizePath(decodedPath);
    }

    private static string DecodeSingleEncodedPath(string rawEncodedPath)
    {
        var pathOnly = StripQueryAndFragment(rawEncodedPath);
        if (string.IsNullOrEmpty(pathOnly) || pathOnly == "/")
        {
            return "/";
        }

        var rawSegments = pathOnly.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var decodedSegments = new List<string>(rawSegments.Length);

        foreach (var rawSeg in rawSegments)
        {
            var decoded = Uri.UnescapeDataString(rawSeg);
            if (decoded.Contains('/') || decoded.Contains('\\') || decoded is "." or "..")
            {
                throw new ArgumentException("Segmento de caminho inválido ou path traversal detectado.");
            }

            decodedSegments.Add(decoded);
        }

        var joined = decodedSegments.Count == 0 ? "/" : "/" + string.Join('/', decodedSegments);
        return IndexRepository.NormalizePath(joined);
    }

    private static void ValidateEncodedPathSegments(string rawEncodedPath)
    {
        if (string.IsNullOrEmpty(rawEncodedPath) || rawEncodedPath == "/")
        {
            return;
        }

        foreach (var rawSeg in rawEncodedPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var unescapedOnce = Uri.UnescapeDataString(rawSeg);
            if (unescapedOnce.Contains('/') || unescapedOnce.Contains('\\') || unescapedOnce is "." or "..")
            {
                throw new ArgumentException("Segmento codificado malicioso detectado no RawTarget.");
            }
        }
    }

    private static string StripQueryAndFragment(string target)
    {
        var idx = target.IndexOfAny(['?', '#']);
        return idx >= 0 ? target[..idx] : target;
    }

    private static void HandleOptions(HttpContext context)
    {
        context.Response.Headers["DAV"] = "1, 2";
        context.Response.Headers["MS-Author-Via"] = "DAV";
        context.Response.Headers["Allow"] = "OPTIONS, PROPFIND, PROPPATCH, GET, HEAD, PUT, MKCOL, MOVE, COPY, DELETE, LOCK, UNLOCK";
        context.Response.StatusCode = StatusCodes.Status200OK;
    }

    private async Task HandlePropFindAsync(HttpContext context, string virtualPath, CancellationToken ct)
    {
        var depthHeader = context.Request.Headers["Depth"].ToString().Trim().ToLowerInvariant();
        var depth = depthHeader switch
        {
            "0" => 0,
            "1" => 1,
            _ => 1 // Limita "infinity" a 1 por segurança/performance
        };

        var resources = new List<WebDavResourceInfo>();

        var folder = await _indexRepository.GetFolderAsync(virtualPath, ct).ConfigureAwait(false);
        if (folder is not null)
        {
            var stats = await _indexRepository.GetStatsAsync(ct).ConfigureAwait(false);
            var quotaUsed = Math.Max(0, stats.TotalBytes);
            var quotaAvailable = Math.Max(0, AppSettings.OnePebibyteBytes - quotaUsed);

            resources.Add(WebDavXmlBuilder.FromFolder(folder, quotaUsed, quotaAvailable));
            if (depth >= 1)
            {
                var (childFolders, childFiles) = await _indexRepository.ListChildrenAsync(virtualPath, ct).ConfigureAwait(false);
                foreach (var cf in childFolders)
                {
                    resources.Add(WebDavXmlBuilder.FromFolder(cf, quotaUsed, quotaAvailable));
                }

                foreach (var cf in childFiles)
                {
                    resources.Add(WebDavXmlBuilder.FromFile(cf));
                }
            }
        }
        else
        {
            var file = await _indexRepository.GetFileAsync(virtualPath, ct).ConfigureAwait(false);
            if (file is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            resources.Add(WebDavXmlBuilder.FromFile(file));
        }

        var xml = WebDavXmlBuilder.BuildPropFindResponse(resources);
        var bytes = Encoding.UTF8.GetBytes(xml);
        context.Response.StatusCode = StatusCodes.Status207MultiStatus;
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private async Task HandleGetOrHeadAsync(HttpContext context, string virtualPath, bool sendBody, CancellationToken ct)
    {
        var file = await _indexRepository.GetFileAsync(virtualPath, ct).ConfigureAwait(false);
        if (file is null)
        {
            var folder = await _indexRepository.GetFolderAsync(virtualPath, ct).ConfigureAwait(false);
            context.Response.StatusCode = folder is not null
                ? StatusCodes.Status405MethodNotAllowed
                : StatusCodes.Status404NotFound;
            return;
        }

        context.Response.Headers["Accept-Ranges"] = "bytes";
        context.Response.Headers.ETag = $"\"{file.ETag}\"";
        context.Response.Headers.LastModified = file.ModifiedUtc.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
        context.Response.ContentType = string.IsNullOrWhiteSpace(file.ContentType)
            ? "application/octet-stream"
            : file.ContentType;

        if (context.Request.Headers.TryGetValue("Range", out var rangeHeaderValues) &&
            !string.IsNullOrWhiteSpace(rangeHeaderValues.ToString()))
        {
            if (!TryParseSingleByteRange(rangeHeaderValues.ToString(), file.Size, out var start, out var end))
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers["Content-Range"] = $"bytes */{file.Size}";
                return;
            }

            var length = end - start + 1;
            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{file.Size}";
            context.Response.ContentLength = length;

            if (sendBody && length > 0)
            {
                await _chunkedStreamService.CopyRangeToStreamAsync(file, start, end, context.Response.Body, ct).ConfigureAwait(false);
            }

            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentLength = file.Size;

        if (sendBody && file.Size > 0)
        {
            await _chunkedStreamService.CopyRangeToStreamAsync(file, 0, file.Size - 1, context.Response.Body, ct).ConfigureAwait(false);
        }
    }

    private async Task HandlePutAsync(HttpContext context, string virtualPath, CancellationToken ct)
    {
        if (virtualPath == "/")
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var existingFolder = await _indexRepository.GetFolderAsync(virtualPath, ct).ConfigureAwait(false);
        if (existingFolder is not null)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var parentPath = IndexRepository.GetParentPath(virtualPath);
        var parentFolder = await _indexRepository.GetFolderAsync(parentPath, ct).ConfigureAwait(false);
        if (parentFolder is null)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        var existedBefore = await _indexRepository.GetFileAsync(virtualPath, ct).ConfigureAwait(false) is not null;

        Directory.CreateDirectory(_options.StagingDirectory);
        var stagingPath = Path.Combine(_options.StagingDirectory, $"{Guid.NewGuid():N}.staging");

        long bytesWritten = 0;
        try
        {
            await using (var fs = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await context.Request.Body.CopyToAsync(fs, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
                bytesWritten = fs.Length;
            }
        }
        catch
        {
            if (File.Exists(stagingPath))
            {
                try { File.Delete(stagingPath); } catch { }
            }

            throw;
        }

        var contentType = context.Request.ContentType;
        var registered = await _indexRepository.UpsertPendingFileAsync(
            virtualPath,
            bytesWritten,
            stagingPath,
            contentType,
            ct).ConfigureAwait(false);

        _transferQueue.EnqueueUpload(registered);

        context.Response.Headers.ETag = $"\"{registered.ETag}\"";
        context.Response.StatusCode = existedBefore ? StatusCodes.Status204NoContent : StatusCodes.Status201Created;
    }

    private async Task HandleMkcolAsync(HttpContext context, string virtualPath, CancellationToken ct)
    {
        try
        {
            await _indexRepository.CreateFolderAsync(virtualPath, ct).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status201Created;
        }
        catch (DirectoryNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
        }
        catch (IOException)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        }
        catch (InvalidOperationException)
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        }
        catch (ArgumentException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
    }

    private async Task HandleMoveOrCopyAsync(HttpContext context, string sourcePath, bool isMove, CancellationToken ct)
    {
        var destHeader = context.Request.Headers["Destination"].ToString().Trim();
        if (string.IsNullOrWhiteSpace(destHeader))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string destRawPath;
        if (destHeader.StartsWith('/'))
        {
            destRawPath = destHeader;
        }
        else if (Uri.TryCreate(destHeader, UriKind.Absolute, out var destUri))
        {
            // Segurança: aceita apenas esquemas http/https e exige o mesmo Host local
            if (!string.Equals(destUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(destUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var reqHost = context.Request.Host;
            var sameHost = string.Equals(destUri.Host, reqHost.Host, StringComparison.OrdinalIgnoreCase);
            var reqPort = reqHost.Port ?? (string.Equals(context.Request.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);
            var samePort = destUri.Port == reqPort || !reqHost.Port.HasValue;

            if (!sameHost || !samePort)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            destRawPath = destUri.AbsolutePath;
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        string destPath;
        try
        {
            destPath = DecodeSingleEncodedPath(destRawPath);
        }
        catch (ArgumentException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var overwriteHeader = context.Request.Headers["Overwrite"].ToString().Trim();
        var overwrite = !string.Equals(overwriteHeader, "F", StringComparison.OrdinalIgnoreCase);

        try
        {
            bool existed;
            if (isMove)
            {
                existed = await _indexRepository.MoveAsync(sourcePath, destPath, overwrite, ct).ConfigureAwait(false);
            }
            else
            {
                var copyResult = await _indexRepository.CopyDetailedAsync(
                    sourcePath,
                    destPath,
                    overwrite,
                    _options.StagingDirectory,
                    ct).ConfigureAwait(false);

                existed = copyResult.ExistedAtDestination;
                foreach (var pendingClone in copyResult.ClonedPendingFiles)
                {
                    _transferQueue.EnqueueUpload(pendingClone);
                }
            }

            context.Response.StatusCode = existed ? StatusCodes.Status204NoContent : StatusCodes.Status201Created;
        }
        catch (FileNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        catch (DirectoryNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
        }
        catch (IOException)
        {
            context.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
        }
        catch (InvalidOperationException)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }

    private async Task HandleDeleteAsync(HttpContext context, string virtualPath, CancellationToken ct)
    {
        try
        {
            await _indexRepository.DeleteToTrashAsync(virtualPath, ct).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (FileNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
        catch (InvalidOperationException)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }

    private async Task HandleLockAsync(HttpContext context, string virtualPath, CancellationToken ct)
    {
        var token = Guid.NewGuid().ToString("D");
        _locks[virtualPath] = token;
        var xml = WebDavXmlBuilder.BuildLockResponse(token, _options.Username);
        var bytes = Encoding.UTF8.GetBytes(xml);

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers["Lock-Token"] = $"<opaquelocktoken:{token}>";
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private void HandleUnlock(HttpContext context, string virtualPath)
    {
        _locks.TryRemove(virtualPath, out _);
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandlePropPatchAsync(HttpContext context, string virtualPath, CancellationToken ct)
    {
        var folder = await _indexRepository.GetFolderAsync(virtualPath, ct).ConfigureAwait(false);
        var file = folder is null ? await _indexRepository.GetFileAsync(virtualPath, ct).ConfigureAwait(false) : null;
        if (folder is null && file is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var xml = WebDavXmlBuilder.BuildPropPatchResponse(virtualPath, folder is not null);
        var bytes = Encoding.UTF8.GetBytes(xml);
        context.Response.StatusCode = StatusCodes.Status207MultiStatus;
        context.Response.ContentType = "application/xml; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.Body.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    public static bool TryParseSingleByteRange(string headerValue, long totalLength, out long start, out long end)
    {
        start = 0;
        end = 0;

        if (totalLength <= 0 || string.IsNullOrWhiteSpace(headerValue))
        {
            return false;
        }

        var trimmed = headerValue.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var spec = trimmed["bytes=".Length..].Trim();
        // Multi-range separado por vírgula não é suportado; rejeitamos com 416 ou pegamos inválido
        if (spec.Contains(','))
        {
            return false;
        }

        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        var startStr = spec[..dash].Trim();
        var endStr = spec[(dash + 1)..].Trim();

        if (string.IsNullOrEmpty(startStr) && string.IsNullOrEmpty(endStr))
        {
            return false;
        }

        if (string.IsNullOrEmpty(startStr))
        {
            // Suffix range: bytes=-N
            if (!long.TryParse(endStr, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
            {
                return false;
            }

            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(startStr, NumberStyles.None, CultureInfo.InvariantCulture, out start))
        {
            return false;
        }

        if (start >= totalLength)
        {
            return false;
        }

        if (string.IsNullOrEmpty(endStr))
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(endStr, NumberStyles.None, CultureInfo.InvariantCulture, out end))
        {
            return false;
        }

        if (end < start)
        {
            return false;
        }

        if (end >= totalLength)
        {
            end = totalLength - 1;
        }

        return true;
    }
}
