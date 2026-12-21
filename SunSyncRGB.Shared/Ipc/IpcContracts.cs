using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Shared.Ipc;

public enum IpcCommandType
{
    GetStatus,
    SetAutoMode,
    SetManualProfile,
    SetAutoTheme,
    SetOverrideToNight,
    SetAutoRevert
}

public sealed record IpcRequest(
    IpcCommandType Command,
    string? Value = null,
    bool? Enabled = null);

public sealed record IpcResponse(
    bool Ok,
    string? Error,
    StatusDto? Status);

public sealed record StatusDto(
    OperatingMode Mode,
    string? ActiveProfile,
    string? ActiveTier,
    string? AutoTheme,
    string? ManualProfile,
    bool OverrideToNight,
    bool AutoRevertAtMorning,
    IReadOnlyList<string> AvailableAutoThemes,
    IReadOnlyList<string> AvailableAllProfiles,
    string MorningResetTime,
    bool OpenRgbConnected,
    string ConfigPath,
    string ProfilesDirectory);
