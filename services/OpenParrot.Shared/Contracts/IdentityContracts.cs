namespace OpenParrot.Shared.Contracts;

public enum UserRole
{
    User = 0,
    Admin = 1
}

public enum SessionPolicyKind
{
    Legacy = 0,
    Admin = 1,
    EndUserApp = 2
}

public sealed record UserDto(
    string UserId,
    string Email,
    string DisplayName,
    UserRole Role,
    bool Disabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt
)
{
    public DateTimeOffset? AvatarUpdatedAt { get; init; }
    public UserErasureJobResponse? Erasure { get; init; }
}

public sealed record CreateUserRequest(
    string Email,
    string DisplayName,
    string Password,
    UserRole Role
);

public sealed record UpdateUserRequest(
    string? DisplayName = null,
    UserRole? Role = null,
    bool? Disabled = null
);

public sealed record ChangePasswordRequest(string NewPassword);

public sealed record LoginRequest(string Email, string Password, string? DeviceName = null);

public sealed record RefreshTokenRequest(string RefreshToken, string? DeviceName = null);

public sealed record AuthTokenResponse(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresAt,
    DateTimeOffset RefreshTokenExpiresAt,
    UserDto User,
    string? SessionId = null,
    SessionPolicyKind SessionPolicy = SessionPolicyKind.EndUserApp,
    DateTimeOffset? AbsoluteSessionExpiresAt = null
);

public sealed record LogoutRequest(string RefreshToken);

public sealed record RefreshTokenSessionRecord(
    string SessionId,
    string UserId,
    string? DeviceName,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastIssuedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset ExpiresAt,
    bool Active,
    DateTimeOffset? RevokedAt,
    string? RevocationReason,
    DateTimeOffset? ReplayDetectedAt,
    SessionPolicyKind SessionPolicy = SessionPolicyKind.Legacy,
    DateTimeOffset? AbsoluteExpiresAt = null
);

public sealed record PasswordResetIssueRequest(
    int? TtlSeconds = null,
    string? Note = null
);

public sealed record PasswordResetRequestRequest(
    string Email
);

public sealed record PasswordResetRequestResponse(
    string Message
);

public sealed record PasswordResetIssueResponse(
    string Token,
    string UserId,
    string Email,
    string DisplayName,
    DateTimeOffset ExpiresAt
);

public sealed record PasswordResetRedeemRequest(
    string Token,
    string NewPassword
);

public sealed record PasswordResetDispatchResponse(
    string UserId,
    string Email,
    DateTimeOffset ExpiresAt,
    string DeliveryId
);

public sealed record InternalServiceTokenRequest(string Audience);

public sealed record InternalServiceTokenResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    string PrincipalName,
    string Scopes,
    string Audience
);

/// <summary>
/// Requests a short-lived token that combines a validated end-user subject
/// with the authenticated calling service. Caller-supplied identity fields
/// are resource constraints only; Identity derives the subject and role from
/// <see cref="SubjectToken"/> and the authorized party from mTLS.
/// </summary>
public sealed record InternalTokenExchangeRequest(
    string SubjectToken,
    string TargetAudience,
    IReadOnlyList<string>? RequestedCapabilities,
    string? UserId = null,
    string? AgentId = null,
    string? RunId = null,
    string? WorkspaceId = null
);

public sealed record InternalTokenExchangeResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    string Subject,
    UserRole Role,
    string AuthorizedParty,
    string Audience,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Resources
);

public sealed record AccessTokenIntrospectionRequest(
    string UserId,
    long SecurityVersion,
    string Jti
);

public sealed record AccessTokenIntrospectionResponse(
    bool Active,
    string? Reason = null
);

public sealed record AccessTokenRevocationRequest(string AccessToken);

public sealed record UserErasureOwnedJob(string AgentId, string JobId);

public sealed record UserErasureDispatchRequest(string JobId, string UserId, string Pseudonym, int BatchSize)
{
    public bool CollectAttachmentsOnly { get; init; }
    public IReadOnlyList<string> OwnedAgentIds { get; init; } = [];
    public IReadOnlyList<UserErasureOwnedJob> OwnedJobs { get; init; } = [];
}
public sealed record UserErasureDispatchResponse(bool Completed)
{
    public IReadOnlyList<string> StorageKeys { get; init; } = [];
    public IReadOnlyList<string> OwnedAgentIds { get; init; } = [];
    public IReadOnlyList<UserErasureOwnedJob> OwnedJobs { get; init; } = [];
}
public sealed record UserAttachmentErasureRequest(string UserId, IReadOnlyList<string> StorageKeys)
{
    public IReadOnlyList<string> OwnedAgentIds { get; init; } = [];
}
public sealed record UserErasureJobResponse(
    string JobId,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset DeadlineAt,
    DateTimeOffset? CompletedAt,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    bool SlaBreached)
{
    public DateTimeOffset? AutomaticStartAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public string? LastErrorCode { get; init; }
}
