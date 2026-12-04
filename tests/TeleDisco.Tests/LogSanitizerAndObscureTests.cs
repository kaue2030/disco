using TeleDisco.Core.Config;
using TeleDisco.Core.Mount;
using Xunit;

namespace TeleDisco.Tests;

public sealed class LogSanitizerAndObscureTests
{
    [Fact]
    public void LogSanitizer_MasksPhoneApiHashOtpBasicAuthAndPasswords()
    {
        const string raw =
            "Login phone=+55 11 98765-4321 api_hash=0123456789abcdef0123456789abcdef " +
            "verification_code=54321 Authorization: Basic dGVsZWRpc2NvOnNlY3JldA== " +
            "RCLONE_WEBDAV_PASS=superSecret123 email=usuario@exemplo.com.br tg://login?token=AbCdEf12345";

        var sanitized = LogSanitizer.Sanitize(raw);

        Assert.DoesNotContain("98765-4321", sanitized);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", sanitized);
        Assert.DoesNotContain("54321", sanitized);
        Assert.DoesNotContain("dGVsZWRpc2NvOnNlY3JldA==", sanitized);
        Assert.DoesNotContain("superSecret123", sanitized);
        Assert.DoesNotContain("usuario@exemplo.com.br", sanitized);
        Assert.DoesNotContain("AbCdEf12345", sanitized);

        Assert.Contains("4321", sanitized); // últimos 4 dígitos preservados no mask de telefone
        Assert.Contains("[REDACTED]", sanitized);
    }

    [Fact]
    public void LogSanitizer_MasksQuotedPasswordsContainingSpaces()
    {
        const string raw = "Config password=\"minha senha 123\" e pass='segredo com espacos' ok";
        var sanitized = LogSanitizer.Sanitize(raw);

        Assert.DoesNotContain("minha senha 123", sanitized);
        Assert.DoesNotContain("segredo com espacos", sanitized);
        Assert.Contains("password=[REDACTED]", sanitized);
        Assert.Contains("pass=[REDACTED]", sanitized);
    }

    [Fact]
    public void DpapiSessionStream_ReadToEofThenWriteSmallerPayload_ReplacesEntireBufferWithoutAppendCorruption()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "TeleDiscoDpapiTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var paths = new AppPaths(tempDir);
            var store = new DpapiSecretStore(paths);
            var initialBytes = "SESSAO_INICIAL_MUITO_MAIOR_QUE_A_SEGUNDA_1234567890"u8.ToArray();
            var updatedBytes = "NOVA_SESSAO_MENOR"u8.ToArray();

            using (var s1 = store.OpenSessionStream())
            {
                s1.Write(initialBytes, 0, initialBytes.Length);
            }

            // Simula comportamento real do WTelegramClient: lê tudo até EOF (Position == Length)
            // e em seguida grava novo snapshot diretamente via Write() sem chamar Seek(0).
            using (var s2 = store.OpenSessionStream())
            {
                var readBuf = new byte[initialBytes.Length];
                var totalRead = s2.Read(readBuf, 0, readBuf.Length);
                Assert.Equal(initialBytes.Length, totalRead);
                Assert.Equal(initialBytes, readBuf);
                Assert.Equal(s2.Length, s2.Position);

                s2.Write(updatedBytes, 0, updatedBytes.Length);
                Assert.Equal(updatedBytes.Length, s2.Length);
            }

            // Reabre do disco e garante que não houve append nem bytes residuais da sessão anterior
            using (var s3 = store.OpenSessionStream())
            {
                var persisted = new byte[s3.Length];
                var read = s3.Read(persisted, 0, persisted.Length);
                Assert.Equal(updatedBytes.Length, read);
                Assert.Equal(updatedBytes, persisted);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("v1.68.2", true)]
    [InlineData("v1.69.0-beta.1", true)]
    [InlineData("v1.0/../../evil", false)]
    [InlineData("not-a-version", false)]
    public void DependencyManager_RcloneVersionRegex_ValidatesStrictVersionFormat(string version, bool expectedValid)
    {
        Assert.Equal(expectedValid, DependencyManager.RcloneVersionRegex().IsMatch(version));
    }

    [Fact]
    public void RcloneMountManager_AddsVfsDiskSpaceTotalSize1P_AndRejectsMalformedSize()
    {
        var psi = RcloneMountManager.BuildMountProcessStartInfo(
            rclonePath: @"C:\tools\rclone.exe",
            driveLetter: "T",
            webDavUrl: "http://127.0.0.1:54321/",
            username: "teledisco",
            plainPassword: "secret",
            cacheDir: @"C:\cache",
            virtualDiskTotalSize: "1P",
            cacheMaxSizeGb: 25);

        var flagIdx = psi.ArgumentList.IndexOf("--vfs-disk-space-total-size");
        Assert.True(flagIdx >= 0);
        Assert.Equal("1P", psi.ArgumentList[flagIdx + 1]);

        var cacheIdx = psi.ArgumentList.IndexOf("--vfs-cache-max-size");
        Assert.True(cacheIdx >= 0);
        Assert.Equal("25G", psi.ArgumentList[cacheIdx + 1]);

        Assert.Throws<ArgumentException>(() =>
            RcloneMountManager.BuildMountProcessStartInfo(
                @"C:\tools\rclone.exe",
                "T",
                "http://127.0.0.1:54321/",
                "teledisco",
                "secret",
                @"C:\cache",
                virtualDiskTotalSize: "1P; calc.exe"));
    }

    [Fact]
    public void AppPaths_CreateDefault_DetectsPortableModeWithMarker_AndBundledRclonePrecedence()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "TeleDiscoPortableTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Sem marcador -> não portátil, mas BundledBinDir aponta para <appRoot>\bin
            var normalPaths = AppPaths.CreateDefault(tempRoot);
            Assert.False(normalPaths.IsPortableMode);
            Assert.Equal(Path.Combine(tempRoot, "bin"), normalPaths.BundledBinDir);

            // Com marcador portable.mode -> modo portátil ativado com dados em <appRoot>\dados
            File.WriteAllText(Path.Combine(tempRoot, "portable.mode"), "portable");
            var portablePaths = AppPaths.CreateDefault(tempRoot);
            Assert.True(portablePaths.IsPortableMode);
            Assert.Equal(Path.Combine(tempRoot, "dados"), portablePaths.BaseDir);
            Assert.Equal(Path.Combine(tempRoot, "bin"), portablePaths.BundledBinDir);

            // rclone.exe em BundledBinDir tem prioridade sobre dados\bin e PATH
            Directory.CreateDirectory(portablePaths.BundledBinDir);
            var bundledRclone = Path.Combine(portablePaths.BundledBinDir, "rclone.exe");
            File.WriteAllBytes(bundledRclone, [0x4D, 0x5A]);

            var depMgr = new DependencyManager(portablePaths);
            Assert.Equal(bundledRclone, depMgr.DetectRclonePath());
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("senha-simples")]
    [InlineData("token-256-bit-super-longo-com-simbolos-!@#$%^&*()_+-=1234567890")]
    [InlineData("Unicode: ação coração 🚀 TeleDisco")]
    public void RcloneObscure_Roundtrip_EncryptsWithRandomIvAndRevealsExactPlaintext(string plain)
    {
        var obscured1 = RcloneObscure.Obscure(plain);
        var obscured2 = RcloneObscure.Obscure(plain);

        // IV aleatório garante ciphertexts distintos para a mesma entrada
        Assert.NotEqual(obscured1, obscured2);

        // Formato Base64URL sem padding
        Assert.DoesNotContain("=", obscured1);
        Assert.DoesNotContain("+", obscured1);
        Assert.DoesNotContain("/", obscured1);

        Assert.Equal(plain, RcloneObscure.Reveal(obscured1));
        Assert.Equal(plain, RcloneObscure.Reveal(obscured2));
    }

    [Fact]
    public void RcloneMountManager_NeverPutsPasswordOrUrlInCommandLineArguments()
    {
        const string secretPass = "MeuSegredoWebDavSuperSecreto";
        const string url = "http://127.0.0.1:54321/";

        var psi = RcloneMountManager.BuildMountProcessStartInfo(
            rclonePath: @"C:\tools\rclone.exe",
            driveLetter: "T",
            webDavUrl: url,
            username: "teledisco",
            plainPassword: secretPass,
            cacheDir: @"C:\cache");

        Assert.False(psi.UseShellExecute);
        Assert.DoesNotContain(psi.ArgumentList, arg => arg.Contains(secretPass, StringComparison.Ordinal));
        Assert.DoesNotContain(psi.ArgumentList, arg => arg.Contains("127.0.0.1", StringComparison.Ordinal));

        Assert.Equal(url, psi.Environment["RCLONE_WEBDAV_URL"]);
        Assert.Equal("other", psi.Environment["RCLONE_WEBDAV_VENDOR"]);
        Assert.Equal("teledisco", psi.Environment["RCLONE_WEBDAV_USER"]);
        Assert.Equal(secretPass, RcloneObscure.Reveal(psi.Environment["RCLONE_WEBDAV_PASS"]!));
    }

    [Fact]
    public void AppSettings_ResolveEffectiveCacheDirectory_IsolatesCustomFolderAndBlocksMountedDriveLoop()
    {
        const string defaultCache = @"C:\Users\Del\AppData\Local\TeleDisco\cache";

        Assert.Equal(defaultCache, AppSettings.ResolveEffectiveCacheDirectory(null, defaultCache, "T"));
        Assert.Equal(defaultCache, AppSettings.ResolveEffectiveCacheDirectory("   ", defaultCache, "T"));

        // Apontar para raiz ou pasta qualquer em D:\ isola automaticamente dentro de TeleDisco-Cache
        Assert.Equal(@"D:\TeleDisco-Cache", AppSettings.ResolveEffectiveCacheDirectory(@"D:\", defaultCache, "T"));
        Assert.Equal(@"D:\MeuCache\TeleDisco-Cache", AppSettings.ResolveEffectiveCacheDirectory(@"D:\MeuCache", defaultCache, "T"));
        Assert.Equal(@"D:\MeuCache\TeleDisco-Cache", AppSettings.ResolveEffectiveCacheDirectory(@"D:\MeuCache\TeleDisco-Cache\", defaultCache, "T"));

        // Bloqueia loop dentro da própria unidade montada T:\
        Assert.Throws<ArgumentException>(() => AppSettings.ResolveEffectiveCacheDirectory(@"T:\", defaultCache, "T"));
        Assert.Throws<ArgumentException>(() => AppSettings.ResolveEffectiveCacheDirectory(@"T:\TempCache", defaultCache, "T"));
    }
}
