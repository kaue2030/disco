using System.Collections.Concurrent;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;
using TL;
using WTelegram;

namespace TeleDisco.Core.Storage;

public sealed class WTelegramBackend : ITelegramBackend
{
    public const int AlignedBlockSize = 512 * 1024; // 524_288 bytes (múltiplo de 4096 e divisor de 1 MiB)
    public const string IndexCaptionPrefix = "TELEDISCO_INDEX:v1:";
    public const string IndexFileName = "teledisco-index-v1.json.gz";

    private readonly DpapiSecretStore _secretStore;
    private readonly ITeleDiscoLogger _logger;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly SemaphoreSlim _dcLock = new(1, 1);
    private readonly ConcurrentDictionary<long, Channel> _channelCache = new();
    private readonly ConcurrentDictionary<(long ChannelId, int MessageId), Document> _documentCache = new();
    private readonly ConcurrentDictionary<int, Client> _dcClients = new();

    private Client? _client;
    private DpapiSessionStream? _sessionStream;
    private AuthState _state = AuthState.Disconnected;
    private TelegramAccountInfo? _currentAccount;
    private DateTime _pinBlockedUntilUtc = DateTime.MinValue;

    public AuthState State => _state;
    public TelegramAccountInfo? CurrentAccount => _currentAccount;

    public event Action<AuthState>? AuthStateChanged;

    public WTelegramBackend(DpapiSecretStore secretStore, ITeleDiscoLogger logger)
    {
        _secretStore = secretStore;
        _logger = logger;

        // Redireciona todo log interno do WTelegramClient passando pelo LogSanitizer (LGPD)
        Helpers.Log = (lvl, msg) =>
        {
            var mapped = lvl switch
            {
                <= 1 => TeleDiscoLogLevel.Debug,
                2 => TeleDiscoLogLevel.Info,
                3 => TeleDiscoLogLevel.Warning,
                _ => TeleDiscoLogLevel.Error
            };

            // Filtra verbosidade excessiva de debug de rede
            if (mapped == TeleDiscoLogLevel.Debug)
            {
                return;
            }

            _logger.Log(mapped, "WTelegram", LogSanitizer.Sanitize(msg));
        };
    }

    public async Task<bool> TryRestoreSessionAsync(int apiId, string apiHash, CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SetState(AuthState.Connecting);
            RecreateClientLocked(apiId, apiHash, configOverride: null);

            if (_client!.UserId == 0)
            {
                DisposeClientLocked();
                SetState(AuthState.Disconnected);
                return false;
            }

            var user = await _client.LoginUserIfNeeded(reloginOnFailedResume: false).ConfigureAwait(false);
            if (user is not null)
            {
                _currentAccount = MapAccount(user);
                SetState(AuthState.Authenticated);
                _logger.Info("WTelegramBackend", $"Sessão restaurada para usuário {_currentAccount.DisplayName}.");
                return true;
            }

            DisposeClientLocked();
            SetState(AuthState.Disconnected);
            return false;
        }
        catch (RpcException rpcEx) when (rpcEx.Code == 401)
        {
            DisposeClientLocked();
            _secretStore.DeleteSession();
            SetState(AuthState.Disconnected);
            _logger.Warn("WTelegramBackend", $"Sessão salva inválida ou revogada ({rpcEx.Message}); solicitando novo login.");
            return false;
        }
        catch (RpcException rpcEx)
        {
            DisposeClientLocked();
            SetState(AuthState.Error);
            _logger.Error("WTelegramBackend", "Falha RPC ao restaurar sessão.", rpcEx);
            throw TranslateRpcException(rpcEx);
        }
        catch (Exception ex)
        {
            DisposeClientLocked();
            _secretStore.DeleteSession();
            SetState(AuthState.Disconnected);
            _logger.Warn("WTelegramBackend", $"Sessão salva não pôde ser retomada; solicitando novo login. ({LogSanitizer.SanitizeException(ex)})");
            return false;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<TelegramAccountInfo> LoginWithQrCodeAsync(
        int apiId,
        string apiHash,
        Action<string, DateTime> onQrUrlGenerated,
        Func<Task<string>>? twoFactorPasswordProvider = null,
        CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SetState(AuthState.Connecting);
            RecreateClientLocked(apiId, apiHash, configOverride: what =>
            {
                if (what == "password" && twoFactorPasswordProvider is not null)
                {
                    SetState(AuthState.WaitingForTwoFactorPassword);
                    return twoFactorPasswordProvider().GetAwaiter().GetResult();
                }

                return null;
            });

            SetState(AuthState.WaitingForQrScan);
            var user = await _client!.LoginWithQRCode(
                (url, expiresUtc) =>
                {
                    onQrUrlGenerated(url, expiresUtc);
                },
                ct: ct).ConfigureAwait(false);

            if (user is null)
            {
                SetState(AuthState.Error);
                throw new InvalidOperationException("Login via QR Code não retornou usuário autenticado.");
            }

            _currentAccount = MapAccount(user);
            SetState(AuthState.Authenticated);
            _logger.Info("WTelegramBackend", $"Login via QR Code concluído para {_currentAccount.DisplayName}.");
            return _currentAccount;
        }
        catch (RpcException rpcEx)
        {
            SetState(AuthState.Error);
            throw TranslateRpcException(rpcEx);
        }
        catch (OperationCanceledException)
        {
            SetState(AuthState.Disconnected);
            throw;
        }
        catch (Exception ex)
        {
            SetState(AuthState.Error);
            _logger.Error("WTelegramBackend", "Erro no login via QR Code.", ex);
            throw;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<string> StartPhoneLoginAsync(int apiId, string apiHash, string phoneNumber, CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SetState(AuthState.Connecting);
            RecreateClientLocked(apiId, apiHash, configOverride: null);

            var nextStep = await _client!.Login(phoneNumber.Trim()).ConfigureAwait(false);
            return HandleLoginResultLocked(nextStep);
        }
        catch (RpcException rpcEx)
        {
            SetState(AuthState.Error);
            throw TranslateRpcException(rpcEx);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<string> SubmitLoginStepAsync(string value, CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is null)
            {
                throw new InvalidOperationException("Cliente Telegram não inicializado. Inicie o login primeiro.");
            }

            var nextStep = await _client.Login(value.Trim()).ConfigureAwait(false);
            return HandleLoginResultLocked(nextStep);
        }
        catch (RpcException rpcEx)
        {
            SetState(AuthState.Error);
            throw TranslateRpcException(rpcEx);
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task LogoutAsync(CancellationToken ct = default)
    {
        await _clientLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                try
                {
                    await _client.Auth_LogOut().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Warn("WTelegramBackend", $"Aviso ao encerrar sessão remota: {LogSanitizer.SanitizeException(ex)}");
                }
            }

            DisposeClientLocked();
            _secretStore.DeleteSession();
            _channelCache.Clear();
            _documentCache.Clear();
            _currentAccount = null;
            SetState(AuthState.Disconnected);
            _logger.Info("WTelegramBackend", "Logout concluído e sessão DPAPI removida.");
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public async Task<long> EnsureStorageChannelAsync(string channelTitle, CancellationToken ct = default)
    {
        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();

        try
        {
            var allChats = await client.Messages_GetAllChats().ConfigureAwait(false);
            Channel? matched = null;

            foreach (var chat in allChats.chats.Values)
            {
                if (chat is Channel ch &&
                    ch.IsActive &&
                    ch.IsChannel &&
                    !ch.flags.HasFlag(Channel.Flags.left) &&
                    string.Equals(ch.title, channelTitle, StringComparison.OrdinalIgnoreCase) &&
                    (ch.flags.HasFlag(Channel.Flags.creator) || ch.admin_rights is not null))
                {
                    matched = ch;
                    break;
                }
            }

            if (matched is not null)
            {
                _channelCache[matched.id] = matched;
                _logger.Info("WTelegramBackend", $"Canal de armazenamento localizado: '{matched.title}' (ID={matched.id}).");
                return matched.id;
            }

            var updates = await client.Channels_CreateChannel(
                title: channelTitle,
                about: "Armazenamento em nuvem privado gerenciado pelo TeleDisco.",
                broadcast: true).ConfigureAwait(false);

            var created = updates.Chats.Values.OfType<Channel>().FirstOrDefault()
                ?? throw new InvalidOperationException($"Não foi possível criar o canal '{channelTitle}'.");

            _channelCache[created.id] = created;
            _logger.Info("WTelegramBackend", $"Canal privado '{created.title}' criado (ID={created.id}).");
            return created.id;
        }
        catch (RpcException rpcEx)
        {
            throw TranslateRpcException(rpcEx);
        }
    }

    public async Task<UploadedTelegramFile> UploadChunkAsync(
        long channelId,
        Stream content,
        string fileName,
        string? caption,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();
        var channel = await ResolveChannelAsync(client, channelId, ct).ConfigureAwait(false);

        try
        {
            var inputFile = await client.UploadFileAsync(
                content,
                fileName,
                (transmitted, _) => progress?.Report(transmitted)).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            var sentMessage = await client.SendMediaAsync(
                new InputPeerChannel(channel.id, channel.access_hash),
                caption ?? string.Empty,
                inputFile,
                mimeType: "application/octet-stream").ConfigureAwait(false);

            var doc = ExtractDocument(sentMessage)
                ?? throw new InvalidOperationException("Mensagem enviada ao Telegram não retornou Document válido.");

            _documentCache[(channelId, sentMessage.id)] = doc;

            return new UploadedTelegramFile(
                ChannelId: channelId,
                MessageId: sentMessage.id,
                DocumentId: doc.id,
                AccessHash: doc.access_hash,
                FileReference: doc.file_reference ?? Array.Empty<byte>(),
                DcId: doc.dc_id,
                Size: doc.size,
                FileName: GetDocumentFileName(doc, fileName));
        }
        catch (RpcException rpcEx)
        {
            throw TranslateRpcException(rpcEx, channelId);
        }
    }

    public async Task<byte[]> DownloadChunkRangeAsync(
        FileChunkRef chunk,
        long offset,
        int length,
        CancellationToken ct = default)
    {
        if (offset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        if (length <= 0)
        {
            return Array.Empty<byte>();
        }

        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();

        var docInfo = GetOrCreateDocumentLocation(chunk);
        var attemptedRefresh = false;

        while (true)
        {
            try
            {
                return await DownloadAlignedBlocksAsync(client, docInfo.DcId, docInfo.Location, offset, length, ct).ConfigureAwait(false);
            }
            catch (RpcException rpcEx) when (IsFileReferenceExpired(rpcEx) && !attemptedRefresh)
            {
                attemptedRefresh = true;
                _logger.Warn("WTelegramBackend", $"FILE_REFERENCE_EXPIRED no chunk msg={chunk.MessageId}. Renovando referência...");
                var refreshed = await RefreshFileReferenceAsync(chunk, ct).ConfigureAwait(false);
                docInfo = GetOrCreateDocumentLocation(refreshed);
            }
            catch (RpcException rpcEx)
            {
                throw TranslateRpcException(rpcEx, chunk.ChannelId, chunk.MessageId);
            }
        }
    }

    public async Task<FileChunkRef> RefreshFileReferenceAsync(FileChunkRef chunk, CancellationToken ct = default)
    {
        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();
        var channel = await ResolveChannelAsync(client, chunk.ChannelId, ct).ConfigureAwait(false);

        try
        {
            var result = await client.Channels_GetMessages(
                new InputChannel(channel.id, channel.access_hash),
                new InputMessageID { id = chunk.MessageId }).ConfigureAwait(false);

            var msg = result.Messages.OfType<Message>().FirstOrDefault(m => m.id == chunk.MessageId);
            var doc = msg is null ? null : ExtractDocument(msg);

            if (doc is null)
            {
                throw new TelegramFileReferenceExpiredException(
                    chunk.ChannelId,
                    chunk.MessageId,
                    $"Mensagem {chunk.MessageId} não encontrada ou sem documento no canal {chunk.ChannelId}.");
            }

            _documentCache[(chunk.ChannelId, chunk.MessageId)] = doc;

            var updated = chunk.Clone();
            updated.DocumentId = doc.id;
            updated.AccessHash = doc.access_hash;
            updated.FileReferenceBytes = doc.file_reference ?? Array.Empty<byte>();
            updated.DcId = doc.dc_id;

            // Atualiza também a referência em memória do chunk recebido
            chunk.FileReferenceBytes = updated.FileReferenceBytes;
            chunk.AccessHash = updated.AccessHash;
            chunk.DcId = updated.DcId;

            return updated;
        }
        catch (RpcException rpcEx)
        {
            throw TranslateRpcException(rpcEx, chunk.ChannelId, chunk.MessageId);
        }
    }

    public async Task<int> PublishIndexSnapshotAsync(
        long channelId,
        byte[] gzipPayload,
        long revision,
        CancellationToken ct = default)
    {
        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();
        var channel = await ResolveChannelAsync(client, channelId, ct).ConfigureAwait(false);

        try
        {
            await using var ms = new MemoryStream(gzipPayload, writable: false);
            var inputFile = await client.UploadFileAsync(ms, IndexFileName).ConfigureAwait(false);

            var peer = new InputPeerChannel(channel.id, channel.access_hash);
            var caption = $"{IndexCaptionPrefix}rev={revision}";
            var sentMessage = await client.SendMediaAsync(peer, caption, inputFile, mimeType: "application/gzip").ConfigureAwait(false);

            if (DateTime.UtcNow >= _pinBlockedUntilUtc)
            {
                try
                {
                    await client.Messages_UpdatePinnedMessage(peer, sentMessage.id, silent: true).ConfigureAwait(false);
                }
                catch (RpcException pinEx) when (pinEx.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase) || pinEx.Code == 420)
                {
                    var waitSecs = pinEx.X > 0 ? pinEx.X : 60;
                    var blockSecs = Math.Max(60, waitSecs + 10);
                    _pinBlockedUntilUtc = DateTime.UtcNow.AddSeconds(blockSecs);
                    _logger.Warn("WTelegramBackend", $"Pin do snapshot pausado por {blockSecs}s devido a FLOOD_WAIT_{waitSecs} (snapshot salvo no histórico do canal).");
                }
                catch (RpcException pinEx)
                {
                    _logger.Warn("WTelegramBackend", $"Snapshot publicado (msg={sentMessage.id}), mas falha ao fixar: {LogSanitizer.SanitizeException(pinEx)}");
                }
            }

            return sentMessage.id;
        }
        catch (RpcException rpcEx)
        {
            throw TranslateRpcException(rpcEx, channelId);
        }
    }

    public async Task<byte[]?> DownloadLatestIndexSnapshotAsync(long channelId, CancellationToken ct = default)
    {
        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();
        var channel = await ResolveChannelAsync(client, channelId, ct).ConfigureAwait(false);
        var peer = new InputPeerChannel(channel.id, channel.access_hash);

        try
        {
            Document? latestIndexDoc = null;
            var latestMsgId = 0;

            // 1. Busca primeiro entre mensagens fixadas
            try
            {
                var pinned = await client.Messages_Search<InputMessagesFilterPinned>(peer, "", 0, 20).ConfigureAwait(false);
                foreach (var msg in pinned.Messages.OfType<Message>())
                {
                    var doc = ExtractDocument(msg);
                    if (doc is not null && IsIndexSnapshotMessage(msg, doc) && msg.id > latestMsgId)
                    {
                        latestMsgId = msg.id;
                        latestIndexDoc = doc;
                    }
                }
            }
            catch (RpcException)
            {
                // Fallback para histórico recente
            }

            // 2. Fallback: varre histórico recente
            if (latestIndexDoc is null)
            {
                var history = await client.Messages_GetHistory(peer, limit: 50).ConfigureAwait(false);
                foreach (var msg in history.Messages.OfType<Message>())
                {
                    var doc = ExtractDocument(msg);
                    if (doc is not null && IsIndexSnapshotMessage(msg, doc) && msg.id > latestMsgId)
                    {
                        latestMsgId = msg.id;
                        latestIndexDoc = doc;
                    }
                }
            }

            if (latestIndexDoc is null)
            {
                return null;
            }

            await using var ms = new MemoryStream();
            await client.DownloadFileAsync(latestIndexDoc, ms).ConfigureAwait(false);
            return ms.ToArray();
        }
        catch (RpcException rpcEx)
        {
            throw TranslateRpcException(rpcEx, channelId);
        }
    }

    public async Task<IReadOnlyList<ChannelFileHeader>> ScanChannelHistoryAsync(long channelId, CancellationToken ct = default)
    {
        var client = EnsureAuthenticatedClient();
        ct.ThrowIfCancellationRequested();
        var channel = await ResolveChannelAsync(client, channelId, ct).ConfigureAwait(false);
        var peer = new InputPeerChannel(channel.id, channel.access_hash);

        var items = new List<ChannelFileHeader>();
        var offsetId = 0;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var batch = await client.Messages_GetHistory(peer, offset_id: offsetId, limit: 100).ConfigureAwait(false);
                if (batch.Messages.Length == 0)
                {
                    break;
                }

                var lowestId = int.MaxValue;
                foreach (var msgBase in batch.Messages)
                {
                    if (msgBase.ID < lowestId)
                    {
                        lowestId = msgBase.ID;
                    }

                    if (msgBase is not Message msg)
                    {
                        continue;
                    }

                    var doc = ExtractDocument(msg);
                    if (doc is null || IsIndexSnapshotMessage(msg, doc))
                    {
                        continue;
                    }

                    _documentCache[(channelId, msg.id)] = doc;
                    items.Add(new ChannelFileHeader(
                        ChannelId: channelId,
                        MessageId: msg.id,
                        DocumentId: doc.id,
                        AccessHash: doc.access_hash,
                        FileReference: doc.file_reference ?? Array.Empty<byte>(),
                        DcId: doc.dc_id,
                        Size: doc.size,
                        FileName: GetDocumentFileName(doc, $"msg_{msg.id}.bin"),
                        Caption: msg.message,
                        DateUtc: DateTime.SpecifyKind(msg.date, DateTimeKind.Utc)));
                }

                if (lowestId == int.MaxValue || lowestId == offsetId || batch.Messages.Length < 100)
                {
                    break;
                }

                offsetId = lowestId;
            }

            return items;
        }
        catch (RpcException rpcEx)
        {
            throw TranslateRpcException(rpcEx, channelId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _clientLock.WaitAsync().ConfigureAwait(false);
        try
        {
            DisposeClientLocked();
        }
        finally
        {
            _clientLock.Release();
            _clientLock.Dispose();
            _dcLock.Dispose();
        }
    }

    private async Task<Client> GetDownloadClientForDcAsync(Client mainClient, int dcId, CancellationToken ct)
    {
        if (dcId <= 0 || (mainClient.TLConfig is not null && dcId == mainClient.TLConfig.this_dc))
        {
            return mainClient;
        }

        if (_dcClients.TryGetValue(dcId, out var cached))
        {
            return cached;
        }

        await _dcLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_dcClients.TryGetValue(dcId, out cached))
            {
                return cached;
            }

            // DC negativo ativa modo media_only no WTelegramClient, evitando sessões completas redundantes
            var dcClient = await mainClient.GetClientForDC(-dcId, true).ConfigureAwait(false);
            _dcClients[dcId] = dcClient;
            return dcClient;
        }
        finally
        {
            _dcLock.Release();
        }
    }

    private async Task<byte[]> DownloadAlignedBlocksAsync(
        Client client,
        int dcId,
        InputDocumentFileLocation location,
        long offset,
        int length,
        CancellationToken ct)
    {
        var downloadClient = await GetDownloadClientForDcAsync(client, dcId, ct).ConfigureAwait(false);

        // Alinhamento obrigatório do Telegram: offset múltiplo de 4096 (usamos blocos de 512 KiB = 524_288)
        // e limit = 524_288 (potência de 2 <= 1 MiB que divide 1 MiB).
        var alignedStart = (offset / AlignedBlockSize) * AlignedBlockSize;
        var targetEnd = offset + length;

        using var collected = new MemoryStream(length);
        var currentOffset = alignedStart;

        while (currentOffset < targetEnd)
        {
            ct.ThrowIfCancellationRequested();

            var fileResult = await downloadClient.Upload_GetFile(
                location: location,
                offset: currentOffset,
                limit: AlignedBlockSize,
                precise: false,
                cdn_supported: false).ConfigureAwait(false);

            if (fileResult is not Upload_File uploadFile || uploadFile.bytes is null || uploadFile.bytes.Length == 0)
            {
                break;
            }

            var blockStart = currentOffset;
            var blockEnd = currentOffset + uploadFile.bytes.Length;

            var sliceStart = Math.Max(offset, blockStart);
            var sliceEnd = Math.Min(targetEnd, blockEnd);

            if (sliceEnd > sliceStart)
            {
                var srcOffset = (int)(sliceStart - blockStart);
                var count = (int)(sliceEnd - sliceStart);
                collected.Write(uploadFile.bytes, srcOffset, count);
            }

            if (uploadFile.bytes.Length < AlignedBlockSize)
            {
                // Fim do documento alcançado
                break;
            }

            currentOffset += uploadFile.bytes.Length;
        }

        return collected.ToArray();
    }

    private (int DcId, InputDocumentFileLocation Location) GetOrCreateDocumentLocation(FileChunkRef chunk)
    {
        if (_documentCache.TryGetValue((chunk.ChannelId, chunk.MessageId), out var cachedDoc))
        {
            return (cachedDoc.dc_id, new InputDocumentFileLocation
            {
                id = cachedDoc.id,
                access_hash = cachedDoc.access_hash,
                file_reference = cachedDoc.file_reference ?? Array.Empty<byte>(),
                thumb_size = string.Empty
            });
        }

        return (chunk.DcId, new InputDocumentFileLocation
        {
            id = chunk.DocumentId,
            access_hash = chunk.AccessHash,
            file_reference = chunk.FileReferenceBytes,
            thumb_size = string.Empty
        });
    }

    private async Task<Channel> ResolveChannelAsync(Client client, long channelId, CancellationToken ct)
    {
        if (_channelCache.TryGetValue(channelId, out var cached))
        {
            return cached;
        }

        ct.ThrowIfCancellationRequested();
        var allChats = await client.Messages_GetAllChats().ConfigureAwait(false);
        foreach (var chat in allChats.chats.Values.OfType<Channel>())
        {
            _channelCache[chat.id] = chat;
        }

        if (_channelCache.TryGetValue(channelId, out cached))
        {
            return cached;
        }

        throw new InvalidOperationException($"Canal Telegram {channelId} não encontrado na conta autenticada.");
    }

    private void RecreateClientLocked(int apiId, string apiHash, Func<string, string?>? configOverride)
    {
        DisposeClientLocked();

        _sessionStream = _secretStore.OpenSessionStream();
        _client = new Client(what => what switch
        {
            "api_id" => apiId.ToString(),
            "api_hash" => apiHash,
            "device_model" => "TeleDisco Desktop",
            "system_version" => Environment.OSVersion.VersionString,
            "app_version" => "1.0.0",
            _ => configOverride?.Invoke(what)
        }, _sessionStream);

        // Permite que o TransferQueue trate FLOOD_WAIT explicitamente com backoff global
        _client.FloodRetryThreshold = 0;
    }

    private void DisposeClientLocked()
    {
        foreach (var (_, dcClient) in _dcClients)
        {
            try
            {
                dcClient.Dispose();
            }
            catch
            {
                // Ignora falha ao fechar conexão secundária
            }
        }

        _dcClients.Clear();

        try
        {
            _client?.Dispose();
        }
        catch
        {
            // Ignora falha ao fechar socket durante limpeza
        }
        finally
        {
            _client = null;
        }

        try
        {
            _sessionStream?.Dispose();
        }
        catch
        {
            // Ignora
        }
        finally
        {
            _sessionStream = null;
        }
    }

    private string HandleLoginResultLocked(string? nextStep)
    {
        if (nextStep is null && _client?.User is not null)
        {
            _currentAccount = MapAccount(_client.User);
            SetState(AuthState.Authenticated);
            _logger.Info("WTelegramBackend", $"Login por telefone concluído para {_currentAccount.DisplayName}.");
            return "authenticated";
        }

        switch (nextStep)
        {
            case "verification_code":
                SetState(AuthState.WaitingForVerificationCode);
                return "verification_code";
            case "password":
                SetState(AuthState.WaitingForTwoFactorPassword);
                return "password";
            case "phone_number":
                SetState(AuthState.WaitingForPhone);
                return "phone_number";
            default:
                SetState(AuthState.Error);
                return nextStep ?? "error";
        }
    }

    private Client EnsureAuthenticatedClient()
    {
        if (_client is null || _state != AuthState.Authenticated)
        {
            throw new InvalidOperationException("Conta Telegram não está autenticada.");
        }

        return _client;
    }

    private void SetState(AuthState newState)
    {
        if (_state == newState)
        {
            return;
        }

        _state = newState;
        AuthStateChanged?.Invoke(newState);
    }

    private static TelegramAccountInfo MapAccount(User user)
    {
        var displayName = string.Join(" ", new[] { user.first_name, user.last_name }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = user.username ?? $"Usuário {user.id}";
        }

        var maskedPhone = string.IsNullOrWhiteSpace(user.phone)
            ? null
            : LogSanitizer.Sanitize("+" + user.phone.TrimStart('+'));

        var isPremium = user.flags.HasFlag(User.Flags.premium);

        return new TelegramAccountInfo(
            UserId: user.id,
            DisplayName: displayName,
            Username: user.username,
            MaskedPhone: maskedPhone,
            IsPremium: isPremium);
    }

    private static Document? ExtractDocument(Message message)
    {
        return message.media is MessageMediaDocument { document: Document doc } ? doc : null;
    }

    private static string GetDocumentFileName(Document doc, string fallback)
    {
        var attr = doc.attributes?.OfType<DocumentAttributeFilename>().FirstOrDefault();
        return !string.IsNullOrWhiteSpace(attr?.file_name) ? attr.file_name : fallback;
    }

    private static bool IsIndexSnapshotMessage(Message msg, Document doc)
    {
        if (!string.IsNullOrEmpty(msg.message) &&
            msg.message.StartsWith(IndexCaptionPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = GetDocumentFileName(doc, string.Empty);
        return string.Equals(name, IndexFileName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFileReferenceExpired(RpcException rpcEx)
    {
        return rpcEx.Message.Contains("FILE_REFERENCE_EXPIRED", StringComparison.OrdinalIgnoreCase)
            || rpcEx.Message.Contains("FILE_REFERENCE_INVALID", StringComparison.OrdinalIgnoreCase);
    }

    private static Exception TranslateRpcException(RpcException rpcEx, long? channelId = null, int? messageId = null)
    {
        if (rpcEx.Message.Contains("FLOOD_WAIT", StringComparison.OrdinalIgnoreCase) || rpcEx.Code == 420)
        {
            var seconds = rpcEx.X > 0 ? rpcEx.X : 30;
            return new TelegramFloodWaitException(seconds, $"Telegram FLOOD_WAIT_{seconds}", rpcEx);
        }

        if (IsFileReferenceExpired(rpcEx))
        {
            return new TelegramFileReferenceExpiredException(
                channelId ?? 0,
                messageId ?? 0,
                $"Referência de arquivo expirada ({rpcEx.Message}).",
                rpcEx);
        }

        return rpcEx;
    }
}
