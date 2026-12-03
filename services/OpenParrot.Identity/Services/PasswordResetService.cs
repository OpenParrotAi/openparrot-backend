using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Identity.Services;

public sealed class PasswordResetService
{
    public const int DefaultTtlSeconds = 600;

    private readonly IdentityDbContext db;
    private readonly UserStore users;
    private readonly TimeProvider timeProvider;

    public PasswordResetService(IdentityDbContext db, UserStore users, TimeProvider timeProvider)
    {
        this.db = db;
        this.users = users;
        this.timeProvider = timeProvider;
    }

    public async Task<PasswordResetIssueResponse> IssueAsync(string userId, PasswordResetIssueRequest request, CancellationToken ct) =>
        await IssueForUserAsync(userId, request, ct)
        ?? throw new InvalidOperationException($"User '{userId}' was not found or is disabled.");

    public async Task<PasswordResetIssueResponse?> IssueForEmailAsync(PasswordResetRequestRequest request, CancellationToken ct)
    {
        if (!IdentityInputPolicy.IsEmailBounded(request.Email))
        {
            return null;
        }

        var normalizedEmail = IdentityInputPolicy.NormalizeEmail(request.Email);
        var userId = await db.Users
            .AsNoTracking()
            .Where(user => user.Email == normalizedEmail && !user.Disabled)
            .Select(user => user.UserId)
            .SingleOrDefaultAsync(ct);
        return userId is null
            ? null
            : await IssueForUserAsync(userId, new PasswordResetIssueRequest(Note: "Self-service password reset request"), ct);
    }

    private async Task<PasswordResetIssueResponse?> IssueForUserAsync(string userId, PasswordResetIssueRequest request, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await LockUserAsync(userId, ct);
        if (user is null || user.Disabled)
        {
            return null;
        }

        await db.PasswordResetTokens
            .Where(token => token.UserId == userId)
            .ExecuteDeleteAsync(ct);

        var token = SecretGenerator.NewOpaqueToken();
        var now = timeProvider.GetUtcNow();
        var ttl = request.TtlSeconds is > 0 and <= DefaultTtlSeconds ? request.TtlSeconds.Value : DefaultTtlSeconds;
        var expires = now.AddSeconds(ttl);
        db.PasswordResetTokens.Add(new PasswordResetTokenEntity
        {
            TokenHash = TokenHasher.Hash(token),
            UserId = user.UserId,
            Note = NormalizeNote(request.Note),
            IssuedAt = now,
            ExpiresAt = expires
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new PasswordResetIssueResponse(token, user.UserId, user.Email, user.DisplayName, expires);
    }

    public async Task<PasswordResetRedeemStatus> RedeemAsync(PasswordResetRedeemRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || request.Token.Trim().Length > IdentityInputPolicy.MaximumTokenLength)
        {
            return PasswordResetRedeemStatus.Invalid;
        }

        if (!IdentityInputPolicy.IsPasswordValid(request.NewPassword))
        {
            return PasswordResetRedeemStatus.WeakPassword;
        }

        var hash = TokenHasher.Hash(request.Token.Trim());
        var userId = await db.PasswordResetTokens
            .AsNoTracking()
            .Where(token => token.TokenHash == hash)
            .Select(token => token.UserId)
            .SingleOrDefaultAsync(ct);
        if (userId is null)
        {
            return PasswordResetRedeemStatus.Invalid;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var user = await LockUserAsync(userId, ct);
        if (user is null || user.Disabled)
        {
            return PasswordResetRedeemStatus.Invalid;
        }

        var now = timeProvider.GetUtcNow();
        var consumed = await db.PasswordResetTokens
            .Where(token => token.TokenHash == hash && token.RedeemedAt == null && token.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(token => token.RedeemedAt, now), ct);
        if (consumed != 1)
        {
            return PasswordResetRedeemStatus.Invalid;
        }

        if (!await users.ChangePasswordAsync(userId, request.NewPassword, ct))
        {
            return PasswordResetRedeemStatus.Invalid;
        }

        await transaction.CommitAsync(ct);
        return PasswordResetRedeemStatus.Success;
    }

    private Task<UserEntity?> LockUserAsync(string userId, CancellationToken ct) =>
        db.Users
            .FromSqlRaw("SELECT * FROM \"Users\" WHERE \"UserId\" = {0} FOR UPDATE", userId)
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);

    private static string? NormalizeNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return null;
        }

        var trimmed = note.Trim();
        return trimmed.Length <= 256 ? trimmed : trimmed[..256];
    }
}

public enum PasswordResetRedeemStatus
{
    Invalid,
    WeakPassword,
    Success
}
