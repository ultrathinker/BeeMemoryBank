namespace BeeMemoryBank.Api.Services;

// ── Update state machine enums ────────────────────────────────────────────────

public enum UpdateFlowStep
{
    Idle,
    Checking,
    UpdateAvailable,
    Downloading,
    ReadyToApply,
    Applying,
    Completed,
    Failed
}

// ── Progress response (mirrors DekRotationProgressResponse shape) ─────────────

public sealed record UpdateProgressResponse(
    UpdateFlowStep CurrentStep,
    string? AvailableVersion,
    int PercentageComplete,
    string? StatusMessage,
    string? ErrorMessage,
    IReadOnlyList<string>? BlockedGates
);
