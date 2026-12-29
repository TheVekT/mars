namespace Mars.Shared.Models;

public static class UpdateCommands
{
    public const string Check = "UPDATE-CHECK";
    public const string Apply = "UPDATE-APPLY";
    public const string Status = "UPDATE-STATUS";
}

public sealed record UpdateCheckResult(string? AvailableVersion);

public sealed record UpdateStatus(string State, string? Version = null, int? Progress = null, string? Message = null);
