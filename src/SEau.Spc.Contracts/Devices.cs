namespace SEau.Spc.Contracts;

public static class DeviceTypes
{
    public const string Tablet = "TABLET";
    public const string Pda = "PDA";
    public const string Pc = "PC";
    public const string Tv = "TV";
}

/// <summary>관리자가 태블릿·PDA 에서 로그인한 상태로 호출해 기기를 등록한다.</summary>
public sealed record DeviceRegisterRequest(
    Guid DeviceId,
    string DeviceType,
    string DeviceName,
    string? Model,
    string? SerialNo,
    string? AppVersion);

/// <summary>DeviceKey 는 이 응답에서 한 번만 내려준다. 기기는 SecureStorage 에 보관한다.</summary>
public sealed record DeviceRegisterResponse(Guid DeviceId, string DeviceKey);

public sealed record DeviceHeartbeatRequest(string? AppVersion);

public sealed record DeviceStatus(Guid DeviceId, string DeviceName, string DeviceType, bool IsBlocked, DateTimeOffset ServerTime);

public sealed record DeviceBlockRequest(string Reason);
