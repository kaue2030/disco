using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using TeleDisco.Core.Storage;
using TeleDisco.Core.WebDav;
using TeleDisco.Tests.Fakes;
using Xunit;

namespace TeleDisco.Tests;

public sealed class WebDavServerTests : IAsyncDisposable
{
    private readonly string _tempDir;
    private readonly FakeTelegramBackend _backend;
    private readonly IndexRepository _repo;
    private readonly ChunkedStreamService _chunkService;
    private readonly TransferQueue _queue;
    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private const string User = "teledisco";
    private const string Pass = "test-256bit-secret-token";

    public WebDavServerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "TeleDiscoWebDavTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _backend = new FakeTelegramBackend();
        var channelId = _backend.SeedChannel();

        _repo = new IndexRepository(Path.Combine(_tempDir, "index.json"), _backend);
        _repo.LoadLocalAsync().GetAwaiter().GetResult();
        _repo.SetPrimaryChannelAsync(channelId).GetAwaiter().GetResult();

        _chunkService = new ChunkedStreamService(_backend, _repo, defaultChunkSizeBytes: 1024 * 1024);
        _queue = new TransferQueue(_chunkService, _repo, maxConcurrency: 1);
        _queue.Start();

        var middleware = new WebDavMiddleware(
            new WebDavOptions
            {
                Username = User,
                Password = Pass,
                StagingDirectory = Path.Combine(_tempDir, "staging")
            },
            _repo,
            _chunkService,
            _queue);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _app = builder.Build();
        _app.Run(middleware.InvokeAsync);
        _app.StartAsync().GetAwaiter().GetResult();

        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _queue.DisposeAsync();
        await _repo.DisposeAsync();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Security_RejectsMissingAuthWrongPasswordOriginHeaderAndInvalidHost()
    {
        // Sem auth -> 401
        var noAuth = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "/"));
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);

        // Senha errada -> 401
        var wrongAuth = CreateAuthorizedRequest(HttpMethod.Options, "/", passwordOverride: "errada");
        var wrongResp = await _client.SendAsync(wrongAuth);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);

        // Header Origin -> 403 (anti-CSRF)
        var originReq = CreateAuthorizedRequest(HttpMethod.Options, "/");
        originReq.Headers.Add("Origin", "https://evil.example");
        var originResp = await _client.SendAsync(originReq);
        Assert.Equal(HttpStatusCode.Forbidden, originResp.StatusCode);

        // Host inválido -> 403 (anti-DNS rebinding)
        var badHostReq = CreateAuthorizedRequest(HttpMethod.Options, "/");
        badHostReq.Headers.Host = "evil.attacker.com";
        var badHostResp = await _client.SendAsync(badHostReq);
        Assert.Equal(HttpStatusCode.Forbidden, badHostResp.StatusCode);
    }

    [Fact]
    public async Task WebDavFullFlow_OptionsMkcolPutPropfindSpecialCharsGetRangeMoveCopyDeleteToTrash()
    {
        // 1. OPTIONS
        var optResp = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Options, "/"));
        Assert.Equal(HttpStatusCode.OK, optResp.StatusCode);
        Assert.True(optResp.Headers.Contains("DAV"));

        // 2. MKCOL
        var mkcolResp = await _client.SendAsync(CreateAuthorizedRequest(new HttpMethod("MKCOL"), "/Projetos"));
        Assert.Equal(HttpStatusCode.Created, mkcolResp.StatusCode);

        // 3. PUT com caracteres especiais (& < >) no nome do arquivo
        var specialFileName = "relatorio & <teste>.txt";
        var encodedUrl = "/Projetos/" + Uri.EscapeDataString(specialFileName);
        var fileBytes = Encoding.UTF8.GetBytes("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ");

        var putReq = CreateAuthorizedRequest(HttpMethod.Put, encodedUrl);
        putReq.Content = new ByteArrayContent(fileBytes);
        var putResp = await _client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.Created, putResp.StatusCode);

        await _queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));

        // 4. PROPFIND Depth 1 -> XML bem formado mesmo com & < >
        var propReq = CreateAuthorizedRequest(new HttpMethod("PROPFIND"), "/Projetos");
        propReq.Headers.Add("Depth", "1");
        var propResp = await _client.SendAsync(propReq);
        Assert.Equal((HttpStatusCode)207, propResp.StatusCode);

        var xmlBody = await propResp.Content.ReadAsStringAsync();
        var xdoc = XDocument.Parse(xmlBody); // Falharia se & < > não tivessem sido escapados!
        XNamespace dav = "DAV:";
        var displayNames = xdoc.Descendants(dav + "displayname").Select(e => e.Value).ToList();
        Assert.Contains(specialFileName, displayNames);

        // 5. GET 200 completo
        var getResp = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Get, encodedUrl));
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal(fileBytes, await getResp.Content.ReadAsByteArrayAsync());

        // 6. GET Range 206 Partial Content
        var rangeReq = CreateAuthorizedRequest(HttpMethod.Get, encodedUrl);
        rangeReq.Headers.Range = new RangeHeaderValue(10, 19);
        var rangeResp = await _client.SendAsync(rangeReq);
        Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
        Assert.Equal("bytes 10-19/36", rangeResp.Content.Headers.ContentRange?.ToString());
        Assert.Equal("ABCDEFGHIJ", await rangeResp.Content.ReadAsStringAsync());

        // 7. GET Range inválido -> 416 Range Not Satisfiable
        var badRangeReq = CreateAuthorizedRequest(HttpMethod.Get, encodedUrl);
        badRangeReq.Headers.TryAddWithoutValidation("Range", "bytes=999-1000");
        var badRangeResp = await _client.SendAsync(badRangeReq);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, badRangeResp.StatusCode);

        // 8. COPY -> cria cópia O(1)
        var copyReq = CreateAuthorizedRequest(new HttpMethod("COPY"), encodedUrl);
        copyReq.Headers.Add("Destination", "http://localhost/Projetos/copia.txt");
        var copyResp = await _client.SendAsync(copyReq);
        Assert.Equal(HttpStatusCode.Created, copyResp.StatusCode);

        // 9. MOVE -> renomeia cópia
        var moveReq = CreateAuthorizedRequest(new HttpMethod("MOVE"), "/Projetos/copia.txt");
        moveReq.Headers.Add("Destination", "http://localhost/Projetos/movido.txt");
        var moveResp = await _client.SendAsync(moveReq);
        Assert.Equal(HttpStatusCode.Created, moveResp.StatusCode);

        var movedGet = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Get, "/Projetos/movido.txt"));
        Assert.Equal(HttpStatusCode.OK, movedGet.StatusCode);

        // 10. DELETE -> Soft-delete para Lixeira Segura
        var delResp = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Delete, "/Projetos/movido.txt"));
        Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);

        var afterDel = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Get, "/Projetos/movido.txt"));
        Assert.Equal(HttpStatusCode.NotFound, afterDel.StatusCode);

        var trash = await _repo.ListTrashAsync();
        Assert.Contains(trash, t => t.OriginalPath == "/Projetos/movido.txt");
    }

    [Fact]
    public async Task WebDav_LiteralPercentEncodingInFilename_NoDoubleDecodingCorruption_AndInvalidDestinationSchemeRejected()
    {
        var mkcol = await _client.SendAsync(CreateAuthorizedRequest(new HttpMethod("MKCOL"), "/Escapes"));
        Assert.Equal(HttpStatusCode.Created, mkcol.StatusCode);

        // Nome literal contendo "%20" e "%25": codificado 1x na URL fica "relatorio%2520final%2525.txt"
        const string literalFileName = "relatorio%20final%25.txt";
        var urlOnceEncoded = "/Escapes/" + Uri.EscapeDataString(literalFileName);
        var content = Encoding.UTF8.GetBytes("conteudo-com-percentual");

        var putReq = CreateAuthorizedRequest(HttpMethod.Put, urlOnceEncoded);
        putReq.Content = new ByteArrayContent(content);
        var putResp = await _client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.Created, putResp.StatusCode);

        await _queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));

        // PROPFIND deve retornar displayname exatamente "relatorio%20final%25.txt"
        var propReq = CreateAuthorizedRequest(new HttpMethod("PROPFIND"), "/Escapes");
        propReq.Headers.Add("Depth", "1");
        var propResp = await _client.SendAsync(propReq);
        Assert.Equal((HttpStatusCode)207, propResp.StatusCode);

        var xdoc = XDocument.Parse(await propResp.Content.ReadAsStringAsync());
        XNamespace dav = "DAV:";
        var displayNames = xdoc.Descendants(dav + "displayname").Select(e => e.Value).ToList();
        Assert.Contains(literalFileName, displayNames);

        // GET no mesmo href codificado 1x deve retornar exatamente o conteúdo original
        var getResp = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Get, urlOnceEncoded));
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        Assert.Equal(content, await getResp.Content.ReadAsByteArrayAsync());

        // Destination com esquemas inválidos (ftp:// e javascript:) devem ser rejeitados com 403
        var ftpCopy = CreateAuthorizedRequest(new HttpMethod("COPY"), urlOnceEncoded);
        ftpCopy.Headers.Add("Destination", "ftp://localhost/Escapes/outro.txt");
        var ftpResp = await _client.SendAsync(ftpCopy);
        Assert.Equal(HttpStatusCode.Forbidden, ftpResp.StatusCode);

        var jsMove = CreateAuthorizedRequest(new HttpMethod("MOVE"), urlOnceEncoded);
        jsMove.Headers.Add("Destination", "javascript:alert(1)");
        var jsResp = await _client.SendAsync(jsMove);
        Assert.Equal(HttpStatusCode.Forbidden, jsResp.StatusCode);
    }

    [Fact]
    public async Task WebDav_CopyOfPendingUploadFile_ClonesIndependentStagingAndUploadsBoth()
    {
        // Pausa a fila para garantir que o arquivo permaneça PendingUpload durante o COPY
        _queue.Pause();
        try
        {
            var payload = Encoding.UTF8.GetBytes("dados-pendentes-para-copia");
            var putReq = CreateAuthorizedRequest(HttpMethod.Put, "/pendente.txt");
            putReq.Content = new ByteArrayContent(payload);
            var putResp = await _client.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.Created, putResp.StatusCode);

            var origMeta = await _repo.GetFileAsync("/pendente.txt");
            Assert.NotNull(origMeta);
            Assert.Equal(Core.Models.FileSyncState.PendingUpload, origMeta!.SyncState);
            Assert.False(string.IsNullOrWhiteSpace(origMeta.LocalStagingPath));

            var copyReq = CreateAuthorizedRequest(new HttpMethod("COPY"), "/pendente.txt");
            copyReq.Headers.Add("Destination", "/copia_pendente.txt?ignorar=1");
            var copyResp = await _client.SendAsync(copyReq);
            Assert.Equal(HttpStatusCode.Created, copyResp.StatusCode);

            var copyMeta = await _repo.GetFileAsync("/copia_pendente.txt");
            Assert.NotNull(copyMeta);
            Assert.Equal(Core.Models.FileSyncState.PendingUpload, copyMeta!.SyncState);
            Assert.NotEqual(origMeta.LocalStagingPath, copyMeta.LocalStagingPath);
            Assert.True(File.Exists(copyMeta.LocalStagingPath!));
        }
        finally
        {
            _queue.Resume();
        }

        await _queue.WaitUntilIdleAsync(TimeSpan.FromSeconds(5));

        var syncedOrig = await _repo.GetFileAsync("/pendente.txt");
        var syncedCopy = await _repo.GetFileAsync("/copia_pendente.txt");
        Assert.Equal(Core.Models.FileSyncState.Synced, syncedOrig!.SyncState);
        Assert.Equal(Core.Models.FileSyncState.Synced, syncedCopy!.SyncState);

        var getCopy = await _client.SendAsync(CreateAuthorizedRequest(HttpMethod.Get, "/copia_pendente.txt"));
        Assert.Equal(HttpStatusCode.OK, getCopy.StatusCode);
        Assert.Equal("dados-pendentes-para-copia", await getCopy.Content.ReadAsStringAsync());

        // Nenhum .staging órfão remanescente
        var remainingStaging = Directory.GetFiles(Path.Combine(_tempDir, "staging"), "*.staging");
        Assert.Empty(remainingStaging);
    }

    [Fact]
    public async Task WebDav_PropFindRoot_ReportsOnePebibyteQuotaUsedAndAvailableBytes()
    {
        var data = new byte[4096];
        var putReq = CreateAuthorizedRequest(HttpMethod.Put, "/quota_check.bin");
        putReq.Content = new ByteArrayContent(data);
        var putResp = await _client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.Created, putResp.StatusCode);

        var propReq = CreateAuthorizedRequest(new HttpMethod("PROPFIND"), "/");
        propReq.Headers.Add("Depth", "0");
        var propResp = await _client.SendAsync(propReq);
        Assert.Equal((HttpStatusCode)207, propResp.StatusCode);

        var xdoc = XDocument.Parse(await propResp.Content.ReadAsStringAsync());
        XNamespace dav = "DAV:";
        var usedStr = xdoc.Descendants(dav + "quota-used-bytes").FirstOrDefault()?.Value;
        var availStr = xdoc.Descendants(dav + "quota-available-bytes").FirstOrDefault()?.Value;

        Assert.NotNull(usedStr);
        Assert.NotNull(availStr);
        var used = long.Parse(usedStr!);
        var avail = long.Parse(availStr!);

        Assert.Equal(4096L, used);
        Assert.Equal(Core.Config.AppSettings.OnePebibyteBytes - 4096L, avail);
    }

    private static HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string path, string? passwordOverride = null)
    {
        var req = new HttpRequestMessage(method, path);
        var creds = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{passwordOverride ?? Pass}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
        return req;
    }
}
