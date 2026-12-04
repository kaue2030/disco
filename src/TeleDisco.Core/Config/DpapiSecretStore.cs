using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TeleDisco.Core.Config;

public sealed record TelegramCredentials(int ApiId, string ApiHash);

public sealed class DpapiSecretStore
{
    private static readonly byte[] CredentialsEntropy = Encoding.UTF8.GetBytes("TeleDisco.Dpapi.Credentials.v1");
    private static readonly byte[] SessionEntropy = Encoding.UTF8.GetBytes("TeleDisco.Dpapi.Session.v1");

    private readonly AppPaths _paths;

    public DpapiSecretStore(AppPaths paths)
    {
        _paths = paths;
    }

    public void SaveCredentials(TelegramCredentials credentials)
    {
        EnsureWindows();
        if (credentials.ApiId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(credentials), "api_id deve ser um número inteiro positivo.");
        }

        if (string.IsNullOrWhiteSpace(credentials.ApiHash))
        {
            throw new ArgumentException("api_hash é obrigatório.", nameof(credentials));
        }

        _paths.EnsureDirectoriesExist();
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(credentials);
        var protectedBytes = ProtectBytes(plainBytes, CredentialsEntropy);
        WriteAllBytesAtomic(_paths.CredentialsFilePath, protectedBytes);
    }

    public TelegramCredentials? LoadCredentials()
    {
        EnsureWindows();
        if (!File.Exists(_paths.CredentialsFilePath))
        {
            return null;
        }

        try
        {
            var protectedBytes = File.ReadAllBytes(_paths.CredentialsFilePath);
            if (protectedBytes.Length == 0)
            {
                return null;
            }

            var plainBytes = UnprotectBytes(protectedBytes, CredentialsEntropy);
            var creds = JsonSerializer.Deserialize<TelegramCredentials>(plainBytes);
            if (creds is null || creds.ApiId <= 0 || string.IsNullOrWhiteSpace(creds.ApiHash))
            {
                return null;
            }

            return creds;
        }
        catch
        {
            return null;
        }
    }

    public void DeleteCredentials()
    {
        if (File.Exists(_paths.CredentialsFilePath))
        {
            File.Delete(_paths.CredentialsFilePath);
        }
    }

    public void DeleteSession()
    {
        if (File.Exists(_paths.SessionFilePath))
        {
            File.Delete(_paths.SessionFilePath);
        }
    }

    public DpapiSessionStream OpenSessionStream()
    {
        EnsureWindows();
        _paths.EnsureDirectoriesExist();
        return new DpapiSessionStream(_paths.SessionFilePath, SessionEntropy);
    }

    internal static byte[] ProtectBytes(byte[] plainBytes, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI é suportado apenas no Windows.");
        }

        return ProtectedData.Protect(plainBytes, entropy, DataProtectionScope.CurrentUser);
    }

    internal static byte[] UnprotectBytes(byte[] protectedBytes, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI é suportado apenas no Windows.");
        }

        return ProtectedData.Unprotect(protectedBytes, entropy, DataProtectionScope.CurrentUser);
    }

    internal static void WriteAllBytesAtomic(string targetPath, byte[] data)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = targetPath + ".tmp";
        File.WriteAllBytes(tmpPath, data);
        File.Move(tmpPath, targetPath, overwrite: true);
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DpapiSecretStore requer Windows (DPAPI CurrentUser).");
        }
    }
}

/// <summary>
/// Stream de sessão para WTelegramClient com criptografia transparente via Windows DPAPI (CurrentUser).
/// </summary>
public sealed class DpapiSessionStream : Stream
{
    private readonly string _filePath;
    private readonly byte[] _entropy;
    private readonly MemoryStream _buffer = new();
    private readonly object _sync = new();
    private bool _dirty;
    private bool _disposed;

    public DpapiSessionStream(string filePath, byte[] entropy)
    {
        _filePath = filePath;
        _entropy = entropy;

        if (File.Exists(_filePath))
        {
            try
            {
                var protectedBytes = File.ReadAllBytes(_filePath);
                if (protectedBytes.Length > 0)
                {
                    var plainBytes = DpapiSecretStore.UnprotectBytes(protectedBytes, _entropy);
                    _buffer.Write(plainBytes, 0, plainBytes.Length);
                    _buffer.Position = 0;
                }
            }
            catch
            {
                // Sessão corrompida ou de outro usuário: reinicia vazia com segurança
                _buffer.SetLength(0);
                _buffer.Position = 0;
            }
        }
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => !_disposed;

    public override long Length
    {
        get
        {
            lock (_sync)
            {
                return _buffer.Length;
            }
        }
    }

    public override long Position
    {
        get
        {
            lock (_sync)
            {
                return _buffer.Position;
            }
        }
        set
        {
            lock (_sync)
            {
                _buffer.Position = value;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_sync)
        {
            return _buffer.Read(buffer, offset, count);
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_sync)
        {
            return _buffer.Seek(offset, origin);
        }
    }

    public override void SetLength(long value)
    {
        lock (_sync)
        {
            _buffer.SetLength(value);
            _dirty = true;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_sync)
        {
            // WTelegramClient lê a sessão inteira na inicialização (deixando Position == Length)
            // e posteriormente grava o snapshot completo em uma única chamada Write().
            // Substituímos integralmente o conteúdo para jamais fazer append ou corromper a sessão.
            _buffer.SetLength(0);
            _buffer.Position = 0;
            _buffer.Write(buffer, offset, count);
            _dirty = true;
            PersistLocked();
        }
    }

    public override void Flush()
    {
        lock (_sync)
        {
            if (_dirty)
            {
                PersistLocked();
            }
        }
    }

    private void PersistLocked()
    {
        if (_disposed)
        {
            return;
        }

        var plain = _buffer.ToArray();
        if (plain.Length == 0)
        {
            _dirty = false;
            return;
        }

        var protectedBytes = DpapiSecretStore.ProtectBytes(plain, _entropy);
        DpapiSecretStore.WriteAllBytesAtomic(_filePath, protectedBytes);
        _dirty = false;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                lock (_sync)
                {
                    if (_dirty)
                    {
                        try
                        {
                            PersistLocked();
                        }
                        catch
                        {
                            // Não lançar exceção durante Dispose
                        }
                    }

                    _buffer.Dispose();
                }
            }

            _disposed = true;
        }

        base.Dispose(disposing);
    }
}
