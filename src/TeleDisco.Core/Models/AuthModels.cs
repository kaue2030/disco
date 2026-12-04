namespace TeleDisco.Core.Models;

public enum AuthState
{
    Disconnected,
    Connecting,
    WaitingForQrScan,
    WaitingForPhone,
    WaitingForVerificationCode,
    WaitingForTwoFactorPassword,
    Authenticated,
    Error
}

public sealed record TelegramAccountInfo(
    long UserId,
    string DisplayName,
    string? Username,
    string? MaskedPhone,
    bool IsPremium);

public sealed record UploadedTelegramFile(
    long ChannelId,
    int MessageId,
    long DocumentId,
    long AccessHash,
    byte[] FileReference,
    int DcId,
    long Size,
    string FileName);

public sealed record ChannelFileHeader(
    long ChannelId,
    int MessageId,
    long DocumentId,
    long AccessHash,
    byte[] FileReference,
    int DcId,
    long Size,
    string FileName,
    string? Caption,
    DateTime DateUtc);
