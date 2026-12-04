using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TeleDisco.Core.Config;
using TeleDisco.Core.Storage;

namespace TeleDisco.Core.WebDav;

public sealed class WebDavServer : IAsyncDisposable
{
    public const string DefaultUsername = "teledisco";

    private readonly IndexRepository _indexRepository;
    private readonly ChunkedStreamService _chunkedStreamService;
    private readonly TransferQueue _transferQueue;
    private readonly string _stagingDirectory;
    private readonly ITeleDiscoLogger _logger;

    private WebApplication? _app;

    public string Username { get; } = DefaultUsername;
    public string Password { get; private set; } = string.Empty;
    public int Port { get; private set; }
    public string BaseUrl => Port > 0 ? $"http://127.0.0.1:{Port}/" : string.Empty;
    public bool IsRunning => _app is not null && Port > 0;

    public WebDavServer(
        IndexRepository indexRepository,
        ChunkedStreamService chunkedStreamService,
        TransferQueue transferQueue,
        string stagingDirectory,
        ITeleDiscoLogger? logger = null)
    {
        _indexRepository = indexRepository;
        _chunkedStreamService = chunkedStreamService;
        _transferQueue = transferQueue;
        _stagingDirectory = stagingDirectory;
        _logger = logger ?? new FileTeleDiscoLogger();
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (IsRunning)
        {
            return;
        }

        // Token aleatório 256-bit (32 bytes) efêmero por execução
        Password = GenerateEphemeralSecret();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            // Escuta EXCLUSIVAMENTE em loopback (127.0.0.1), porta efêmera livre (0)
            kestrel.Listen(IPAddress.Loopback, 0);
            kestrel.Limits.MaxRequestBodySize = null; // Permite arquivos > 30 MB sem corte
            kestrel.Limits.MinRequestBodyDataRate = null;
            kestrel.Limits.MinResponseDataRate = null;
        });

        var app = builder.Build();
        var options = new WebDavOptions
        {
            Username = Username,
            Password = Password,
            StagingDirectory = _stagingDirectory
        };

        var middleware = new WebDavMiddleware(
            options,
            _indexRepository,
            _chunkedStreamService,
            _transferQueue,
            _logger);

        app.Run(middleware.InvokeAsync);

        await app.StartAsync(ct).ConfigureAwait(false);

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        var boundAddress = addresses?.FirstOrDefault()
            ?? throw new InvalidOperationException("Kestrel não retornou endereço vinculado.");

        var uri = new Uri(boundAddress);
        Port = uri.Port;
        _app = app;

        _logger.Info("WebDavServer", $"Servidor WebDAV iniciado exclusivamente em 127.0.0.1:{Port}.");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_app is null)
        {
            return;
        }

        try
        {
            await _app.StopAsync(ct).ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _app = null;
            Port = 0;
            Password = string.Empty;
            _logger.Info("WebDavServer", "Servidor WebDAV encerrado.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    public static string GenerateEphemeralSecret()
    {
        Span<byte> bytes = stackalloc byte[32]; // 256 bits
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
