using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;
using TeleDisco.Core.Config;
using TeleDisco.Core.Models;
using TeleDisco.Core.Storage;

namespace TeleDisco.App.ViewModels;

public sealed class LoginViewModel : ObservableObject
{
    private readonly ITelegramBackend _backend;
    private readonly DpapiSecretStore _secretStore;
    private readonly ITeleDiscoLogger _logger;
    private readonly Func<Task> _onAuthenticated;
    private readonly Func<Task> _onBeforeLogout;

    private CancellationTokenSource? _qrCts;
    private CancellationTokenSource? _restoreCts;
    private TaskCompletionSource<string>? _qrTwoFactorTcs;

    private string _apiIdText = string.Empty;
    private string _apiHash = string.Empty;
    private string _phoneNumber = string.Empty;
    private string _verificationCode = string.Empty;
    private string _twoFactorPassword = string.Empty;
    private string _statusMessage = "Configure seu api_id e api_hash do Telegram para começar.";
    private BitmapImage? _qrCodeImage;
    private string _qrHintText = "Escaneie com a câmera do Telegram no celular.";
    private bool _isCodeStepVisible;
    private bool _isTwoFactorStepVisible;
    private bool _isAuthenticated;
    private bool _isRestoringSession;
    private bool _hasSavedCredentials;
    private bool _isCredentialsExpanded = true;
    private bool _isQrMode = true;
    private string _accountDisplayName = string.Empty;
    private string _accountSummary = "Não conectado";

    public event Action? TwoFactorPasswordCleared;

    public string ApiIdText
    {
        get => _apiIdText;
        set => SetProperty(ref _apiIdText, value);
    }

    public string ApiHash
    {
        get => _apiHash;
        set => SetProperty(ref _apiHash, value);
    }

    public string PhoneNumber
    {
        get => _phoneNumber;
        set => SetProperty(ref _phoneNumber, value);
    }

    public string VerificationCode
    {
        get => _verificationCode;
        set => SetProperty(ref _verificationCode, value);
    }

    public string TwoFactorPassword
    {
        get => _twoFactorPassword;
        set => SetProperty(ref _twoFactorPassword, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public BitmapImage? QrCodeImage
    {
        get => _qrCodeImage;
        set
        {
            if (SetProperty(ref _qrCodeImage, value))
            {
                OnPropertyChanged(nameof(HasQrCodeImage));
                OnPropertyChanged(nameof(HasNoQrCodeImage));
            }
        }
    }

    public bool HasQrCodeImage => QrCodeImage is not null;
    public bool HasNoQrCodeImage => QrCodeImage is null;

    public string QrHintText
    {
        get => _qrHintText;
        set => SetProperty(ref _qrHintText, value);
    }

    public bool IsCodeStepVisible
    {
        get => _isCodeStepVisible;
        set => SetProperty(ref _isCodeStepVisible, value);
    }

    public bool IsTwoFactorStepVisible
    {
        get => _isTwoFactorStepVisible;
        set => SetProperty(ref _isTwoFactorStepVisible, value);
    }

    public bool IsAuthenticated
    {
        get => _isAuthenticated;
        set
        {
            if (SetProperty(ref _isAuthenticated, value))
            {
                OnPropertyChanged(nameof(IsNotAuthenticated));
                LogoutCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsNotAuthenticated => !IsAuthenticated;

    public bool IsRestoringSession
    {
        get => _isRestoringSession;
        set
        {
            if (SetProperty(ref _isRestoringSession, value))
            {
                OnPropertyChanged(nameof(IsNotRestoringSession));
            }
        }
    }

    public bool IsNotRestoringSession => !IsRestoringSession;

    public bool HasSavedCredentials
    {
        get => _hasSavedCredentials;
        set => SetProperty(ref _hasSavedCredentials, value);
    }

    public bool IsCredentialsExpanded
    {
        get => _isCredentialsExpanded;
        set => SetProperty(ref _isCredentialsExpanded, value);
    }

    public bool IsQrMode
    {
        get => _isQrMode;
        set
        {
            if (SetProperty(ref _isQrMode, value))
            {
                OnPropertyChanged(nameof(IsPhoneMode));
            }
        }
    }

    public bool IsPhoneMode => !IsQrMode;

    public string AccountDisplayName
    {
        get => _accountDisplayName;
        set => SetProperty(ref _accountDisplayName, value);
    }

    public string AccountSummary
    {
        get => _accountSummary;
        set => SetProperty(ref _accountSummary, value);
    }

    public RelayCommand OpenMyTelegramCommand { get; }
    public RelayCommand SaveCredentialsCommand { get; }
    public RelayCommand ToggleCredentialsCommand { get; }
    public RelayCommand SelectQrModeCommand { get; }
    public RelayCommand SelectPhoneModeCommand { get; }
    public AsyncRelayCommand StartQrLoginCommand { get; }
    public RelayCommand CancelQrLoginCommand { get; }
    public AsyncRelayCommand CancelRestoreAndSwitchAccountCommand { get; }
    public AsyncRelayCommand StartPhoneLoginCommand { get; }
    public AsyncRelayCommand SubmitCodeCommand { get; }
    public AsyncRelayCommand SubmitTwoFactorCommand { get; }
    public AsyncRelayCommand LogoutCommand { get; }

    public LoginViewModel(
        ITelegramBackend backend,
        DpapiSecretStore secretStore,
        ITeleDiscoLogger logger,
        Func<Task> onAuthenticated,
        Func<Task> onBeforeLogout)
    {
        _backend = backend;
        _secretStore = secretStore;
        _logger = logger;
        _onAuthenticated = onAuthenticated;
        _onBeforeLogout = onBeforeLogout;

        _backend.AuthStateChanged += OnBackendAuthStateChanged;

        OpenMyTelegramCommand = new RelayCommand(OpenMyTelegram);
        SaveCredentialsCommand = new RelayCommand(SaveCredentials);
        ToggleCredentialsCommand = new RelayCommand(() => IsCredentialsExpanded = !IsCredentialsExpanded);
        SelectQrModeCommand = new RelayCommand(SelectQrMode);
        SelectPhoneModeCommand = new RelayCommand(SelectPhoneMode);
        StartQrLoginCommand = new AsyncRelayCommand(StartQrLoginAsync, onError: HandleCommandError);
        CancelQrLoginCommand = new RelayCommand(CancelQrLogin);
        CancelRestoreAndSwitchAccountCommand = new AsyncRelayCommand(CancelRestoreAndSwitchAccountAsync, onError: HandleCommandError);
        StartPhoneLoginCommand = new AsyncRelayCommand(StartPhoneLoginAsync, onError: HandleCommandError);
        SubmitCodeCommand = new AsyncRelayCommand(SubmitVerificationCodeAsync, onError: HandleCommandError);
        SubmitTwoFactorCommand = new AsyncRelayCommand(SubmitTwoFactorAsync, onError: HandleCommandError);
        LogoutCommand = new AsyncRelayCommand(LogoutAsync, () => IsAuthenticated, HandleCommandError);
    }

    public void LoadSavedCredentials()
    {
        var saved = _secretStore.LoadCredentials();
        if (saved is not null)
        {
            ApiIdText = saved.ApiId.ToString();
            ApiHash = saved.ApiHash;
            HasSavedCredentials = true;
            IsCredentialsExpanded = false;
            StatusMessage = "Credenciais API carregadas com segurança (DPAPI Windows).";
        }
        else
        {
            HasSavedCredentials = false;
            IsCredentialsExpanded = true;
        }
    }

    public async Task TryAutoRestoreAsync()
    {
        var saved = _secretStore.LoadCredentials();
        if (saved is null)
        {
            return;
        }

        _restoreCts?.Cancel();
        _restoreCts?.Dispose();
        _restoreCts = new CancellationTokenSource();

        IsRestoringSession = true;
        StatusMessage = "Entrando na sua conta usando o login salvo...";

        try
        {
            var restored = await _backend.TryRestoreSessionAsync(saved.ApiId, saved.ApiHash, _restoreCts.Token);
            if (restored && _backend.CurrentAccount is not null)
            {
                UpdateAuthenticatedAccount(_backend.CurrentAccount);
                IsRestoringSession = false;
                await _onAuthenticated();
                return;
            }

            IsRestoringSession = false;
            StatusMessage = "Escaneie o QR Code ou entre com seu telefone para conectar.";
            if (IsQrMode && !IsAuthenticated)
            {
                _ = SafeAutoStartQrAsync();
            }
        }
        catch (OperationCanceledException)
        {
            IsRestoringSession = false;
            StatusMessage = "Restauração cancelada. Escolha como deseja entrar.";
        }
        catch (Exception ex)
        {
            IsRestoringSession = false;
            HandleCommandError(ex);
        }
    }

    private async Task SafeAutoStartQrAsync()
    {
        try
        {
            if (!IsAuthenticated && HasSavedCredentials && IsQrMode && !StartQrLoginCommand.IsExecuting)
            {
                await StartQrLoginAsync();
            }
        }
        catch (Exception ex)
        {
            HandleCommandError(ex);
        }
    }

    private void SelectQrMode()
    {
        IsQrMode = true;
        if (!IsAuthenticated && HasSavedCredentials && QrCodeImage is null && !StartQrLoginCommand.IsExecuting)
        {
            _ = SafeAutoStartQrAsync();
        }
    }

    private void SelectPhoneMode()
    {
        IsQrMode = false;
        CancelQrLogin();
    }

    private async Task CancelRestoreAndSwitchAccountAsync()
    {
        _restoreCts?.Cancel();
        CancelQrLogin();
        IsRestoringSession = false;
        await _onBeforeLogout();
        await _backend.LogoutAsync();
        IsAuthenticated = false;
        AccountDisplayName = string.Empty;
        AccountSummary = "Não conectado";
        StatusMessage = "Sessão limpa. Entre com outra conta via QR Code ou Telefone.";
    }

    private void OpenMyTelegram()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://my.telegram.org") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Não foi possível abrir o navegador: {LogSanitizer.SanitizeException(ex)}";
        }
    }

    private void SaveCredentials()
    {
        if (!TryValidateCredentials(out var apiId, out var apiHash, out var error))
        {
            StatusMessage = error;
            return;
        }

        _secretStore.SaveCredentials(new TelegramCredentials(apiId, apiHash));
        HasSavedCredentials = true;
        IsCredentialsExpanded = false;
        StatusMessage = "Credenciais API salvas com criptografia DPAPI (usuário atual do Windows).";
        _logger.Info("LoginViewModel", "Credenciais API salvas via DPAPI.");

        if (!IsAuthenticated && IsQrMode && QrCodeImage is null && !StartQrLoginCommand.IsExecuting)
        {
            _ = SafeAutoStartQrAsync();
        }
    }

    private async Task StartQrLoginAsync()
    {
        if (!TryValidateCredentials(out var apiId, out var apiHash, out var error))
        {
            IsCredentialsExpanded = true;
            StatusMessage = error;
            return;
        }

        _secretStore.SaveCredentials(new TelegramCredentials(apiId, apiHash));
        HasSavedCredentials = true;
        IsCredentialsExpanded = false;

        CancelQrLogin();
        _qrCts = new CancellationTokenSource();
        IsTwoFactorStepVisible = false;
        StatusMessage = "Gerando QR Code de autenticação...";

        try
        {
            var account = await _backend.LoginWithQrCodeAsync(
                apiId,
                apiHash,
                onQrUrlGenerated: (url, expiresUtc) =>
                {
                    var img = GenerateQrBitmap(url);
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        QrCodeImage = img;
                        QrHintText = $"Válido até {expiresUtc.ToLocalTime():HH:mm:ss} — renovado automaticamente.";
                        StatusMessage = "Aguardando leitura do QR Code no celular...";
                    });
                },
                twoFactorPasswordProvider: () =>
                {
                    _qrTwoFactorTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        IsTwoFactorStepVisible = true;
                        StatusMessage = "Sua conta exige senha de Verificação em Duas Etapas (2FA). Informe abaixo e confirme.";
                    });
                    return _qrTwoFactorTcs.Task;
                },
                ct: _qrCts.Token);

            QrCodeImage = null;
            IsTwoFactorStepVisible = false;
            TwoFactorPassword = string.Empty;
            TwoFactorPasswordCleared?.Invoke();
            UpdateAuthenticatedAccount(account);
            await _onAuthenticated();
        }
        catch (OperationCanceledException)
        {
            QrCodeImage = null;
            StatusMessage = "Login por QR Code cancelado.";
        }
    }

    private void CancelQrLogin()
    {
        _qrTwoFactorTcs?.TrySetCanceled();
        _qrTwoFactorTcs = null;

        if (_qrCts is not null)
        {
            _qrCts.Cancel();
            _qrCts.Dispose();
            _qrCts = null;
        }

        QrCodeImage = null;
    }

    private async Task StartPhoneLoginAsync()
    {
        if (!TryValidateCredentials(out var apiId, out var apiHash, out var error))
        {
            IsCredentialsExpanded = true;
            StatusMessage = error;
            return;
        }

        if (string.IsNullOrWhiteSpace(PhoneNumber))
        {
            StatusMessage = "Informe seu telefone com código do país e DDD (ex.: +55 11 99999-9999).";
            return;
        }

        _secretStore.SaveCredentials(new TelegramCredentials(apiId, apiHash));
        HasSavedCredentials = true;
        IsCredentialsExpanded = false;
        StatusMessage = "Solicitando código de verificação ao Telegram...";
        var next = await _backend.StartPhoneLoginAsync(apiId, apiHash, PhoneNumber);
        await HandlePhoneStepResultAsync(next);
    }

    private async Task SubmitVerificationCodeAsync()
    {
        if (string.IsNullOrWhiteSpace(VerificationCode))
        {
            StatusMessage = "Digite o código recebido no Telegram.";
            return;
        }

        StatusMessage = "Validando código de verificação...";
        var code = VerificationCode;
        VerificationCode = string.Empty;
        var next = await _backend.SubmitLoginStepAsync(code);
        await HandlePhoneStepResultAsync(next);
    }

    private async Task SubmitTwoFactorAsync()
    {
        if (string.IsNullOrWhiteSpace(TwoFactorPassword))
        {
            StatusMessage = "Digite sua senha de Verificação em Duas Etapas (2FA).";
            return;
        }

        var pwd = TwoFactorPassword;
        TwoFactorPassword = string.Empty;
        TwoFactorPasswordCleared?.Invoke();

        if (_qrTwoFactorTcs is not null && !_qrTwoFactorTcs.Task.IsCompleted)
        {
            StatusMessage = "Validando senha 2FA...";
            _qrTwoFactorTcs.TrySetResult(pwd);
            return;
        }

        StatusMessage = "Validando senha 2FA...";
        var next = await _backend.SubmitLoginStepAsync(pwd);
        await HandlePhoneStepResultAsync(next);
    }

    private async Task HandlePhoneStepResultAsync(string nextStep)
    {
        switch (nextStep)
        {
            case "verification_code":
                IsCodeStepVisible = true;
                IsTwoFactorStepVisible = false;
                StatusMessage = "Código enviado! Digite o código recebido no seu Telegram.";
                break;
            case "password":
                IsCodeStepVisible = false;
                IsTwoFactorStepVisible = true;
                StatusMessage = "Conta protegida por 2FA. Digite sua senha de verificação em duas etapas.";
                break;
            case "authenticated":
                IsCodeStepVisible = false;
                IsTwoFactorStepVisible = false;
                if (_backend.CurrentAccount is not null)
                {
                    UpdateAuthenticatedAccount(_backend.CurrentAccount);
                }

                await _onAuthenticated();
                break;
            default:
                StatusMessage = $"Etapa adicional solicitada pelo Telegram: {nextStep}";
                break;
        }
    }

    private async Task LogoutAsync()
    {
        CancelQrLogin();
        StatusMessage = "Desmontando unidade e encerrando sessão...";
        await _onBeforeLogout();
        await _backend.LogoutAsync();

        IsAuthenticated = false;
        IsCodeStepVisible = false;
        IsTwoFactorStepVisible = false;
        AccountDisplayName = string.Empty;
        AccountSummary = "Não conectado";
        StatusMessage = "Sessão encerrada com segurança.";
    }

    private void UpdateAuthenticatedAccount(TelegramAccountInfo account)
    {
        IsAuthenticated = true;
        AccountDisplayName = account.DisplayName;
        var handle = string.IsNullOrWhiteSpace(account.Username) ? "" : $" (@{account.Username})";
        var plan = account.IsPremium ? "Premium" : "Padrão";
        AccountSummary = $"{account.DisplayName}{handle} · {plan}";
        StatusMessage = $"Conectado ao Telegram como {account.DisplayName}.";
    }

    private void OnBackendAuthStateChanged(AuthState state)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (state == AuthState.Authenticated && _backend.CurrentAccount is not null)
            {
                UpdateAuthenticatedAccount(_backend.CurrentAccount);
            }
            else if (state == AuthState.Disconnected)
            {
                IsAuthenticated = false;
                AccountDisplayName = string.Empty;
            }
        });
    }

    private bool TryValidateCredentials(out int apiId, out string apiHash, out string error)
    {
        apiId = 0;
        apiHash = ApiHash.Trim();
        error = string.Empty;

        if (!int.TryParse(ApiIdText.Trim(), out apiId) || apiId <= 0)
        {
            error = "Informe um API ID numérico válido obtido em https://my.telegram.org.";
            return false;
        }

        if (apiHash.Length < 16)
        {
            error = "Informe o API Hash de 32 caracteres obtido em https://my.telegram.org.";
            return false;
        }

        return true;
    }

    private void HandleCommandError(Exception ex)
    {
        var safe = LogSanitizer.SanitizeException(ex);
        StatusMessage = $"Erro: {safe}";
        _logger.Error("LoginViewModel", "Erro de autenticação.", ex);
    }

    private static BitmapImage GenerateQrBitmap(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.Q);
        using var pngQr = new PngByteQRCode(data);
        var pngBytes = pngQr.GetGraphic(10);

        using var ms = new MemoryStream(pngBytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = ms;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
