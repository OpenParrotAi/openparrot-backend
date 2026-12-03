using Microsoft.EntityFrameworkCore;
using OpenParrot.Identity.Data;
using OpenParrot.Shared.Contracts;

namespace OpenParrot.Identity.Services;

public sealed class UserStore
{
    private readonly IdentityDbContext _db;
    private readonly PasswordHasher _hasher;
    private readonly TokenService _tokens;

    public UserStore(IdentityDbContext db, PasswordHasher hasher, TokenService tokens)
    {
        _db = db;
        _hasher = hasher;
        _tokens = tokens;
    }

    public async Task<UserDto?> FindByIdAsync(string userId, CancellationToken ct)
    {
        var entity = await _db.Users.FindAsync([userId], ct);
        return entity is null ? null : await MapToDtoAsync(entity, ct);
    }

    public async Task<UserDto?> FindByEmailAsync(string email, CancellationToken ct)
    {
        var normalized = NormalizeEmail(email);
        var entity = await _db.Users.FirstOrDefaultAsync(u => u.Email == normalized, ct);
        return entity is null ? null : await MapToDtoAsync(entity, ct);
    }

    public async Task<UserEntity?> FindEntityByEmailAsync(string email, CancellationToken ct)
    {
        var normalized = NormalizeEmail(email);
        return await _db.Users.FirstOrDefaultAsync(u => u.Email == normalized, ct);
    }

    public async Task<IReadOnlyList<UserDto>> ListAsync(CancellationToken ct)
    {
        var rows = await _db.Users.ToListAsync(ct);
        var avatarUpdatedAt = await _db.UserAvatars.ToDictionaryAsync(x => x.UserId, x => (DateTimeOffset?)x.UpdatedAt, ct);
        var erasures = await _db.UserErasureJobs.AsNoTracking().Where(x => x.UserId != null)
            .ToDictionaryAsync(x => x.UserId!, ct);
        return rows
            .OrderBy(u => u.CreatedAt)
            .Select(u => MapToDto(u, avatarUpdatedAt.GetValueOrDefault(u.UserId)) with
            { Erasure = erasures.TryGetValue(u.UserId, out var job) ? UserErasureService.Map(job, DateTimeOffset.UtcNow) : null })
            .ToList();
    }

    public async Task<UserDto> CreateAsync(CreateUserRequest request, CancellationToken ct)
    {
        if (!IdentityInputPolicy.IsEmailBounded(request.Email))
        {
            throw new ArgumentException($"Email must be between 1 and {IdentityInputPolicy.MaximumEmailLength} characters.");
        }
        var email = NormalizeEmail(request.Email);
        if (await _db.Users.AnyAsync(u => u.Email == email, ct))
        {
            throw new InvalidOperationException($"A user with email '{email}' already exists.");
        }
        IdentityInputPolicy.ValidatePassword(request.Password);
        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            throw new ArgumentException("DisplayName is required.");
        }

        var now = DateTimeOffset.UtcNow;
        var entity = new UserEntity
        {
            UserId = Guid.NewGuid().ToString("N"),
            Email = email,
            DisplayName = request.DisplayName.Trim(),
            PasswordHash = _hasher.Hash(request.Password),
            Role = request.Role.ToString(),
            Disabled = false,
            SecurityVersion = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.Users.Add(entity);
        await _db.SaveChangesAsync(ct);
        return MapToDto(entity, null);
    }

    public async Task<UserDto?> UpdateAsync(string userId, UpdateUserRequest request, CancellationToken ct)
    {
        var transaction = _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        await using var ownedTransaction = transaction;
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(184735091);", ct);
        var entity = await _db.Users.FromSqlInterpolated($@"SELECT * FROM ""Users"" WHERE ""UserId"" = {userId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (entity is null)
        {
            return null;
        }
        if (await _db.UserErasureJobs.AnyAsync(x => x.UserId == userId, ct))
            throw new InvalidOperationException("An account pending erasure cannot be changed or reactivated.");
        var roleChanged = request.Role is not null
            && !string.Equals(entity.Role, request.Role.Value.ToString(), StringComparison.OrdinalIgnoreCase);
        var disabledNow = request.Disabled == true && !entity.Disabled;
        if (request.DisplayName is not null)
        {
            if (string.IsNullOrWhiteSpace(request.DisplayName))
            {
                throw new ArgumentException("DisplayName must not be empty.");
            }
            entity.DisplayName = request.DisplayName.Trim();
        }
        if (request.Role is not null)
        {
            await EnsureNotRemovingLastEnabledAdminAsync(entity, request.Role.Value.ToString(), request.Disabled ?? entity.Disabled, deleting: false, ct);
            entity.Role = request.Role.Value.ToString();
        }
        if (request.Disabled is not null)
        {
            await EnsureNotRemovingLastEnabledAdminAsync(entity, request.Role?.ToString() ?? entity.Role, request.Disabled.Value, deleting: false, ct);
            entity.Disabled = request.Disabled.Value;
        }
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        if (roleChanged || disabledNow)
        {
            await _tokens.RevokeAllSessionsAsync(userId, initiatedByAdmin: true, ct);
        }
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
        var avatar = await _db.UserAvatars.FindAsync([entity.UserId], ct);
        return MapToDto(entity, avatar?.UpdatedAt);
    }

    public async Task<bool> ChangePasswordAsync(string userId, string newPassword, CancellationToken ct)
    {
        IdentityInputPolicy.ValidatePassword(newPassword);
        var transaction = _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(ct)
            : null;
        await using var ownedTransaction = transaction;
        var entity = await _db.Users.FindAsync([userId], ct);
        if (entity is null)
        {
            return false;
        }
        entity.PasswordHash = _hasher.Hash(newPassword);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        await _tokens.RevokeAllSessionsAsync(userId, initiatedByAdmin: true, ct);
        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }
        return true;
    }

    public async Task<bool> DeleteAsync(string userId, CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        await _db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(184735091);", ct);
        var entity = await _db.Users.FromSqlInterpolated($@"SELECT * FROM ""Users"" WHERE ""UserId"" = {userId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (entity is null)
        {
            return false;
        }
        await EnsureNotRemovingLastEnabledAdminAsync(entity, entity.Role, entity.Disabled, deleting: true, ct);
        await _tokens.RevokeAllSessionsAsync(userId, initiatedByAdmin: true, ct);
        _db.Users.Remove(entity);
        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public bool VerifyPassword(UserEntity entity, string password) =>
        _hasher.Verify(password, entity.PasswordHash);

    public bool VerifyPasswordForLogin(UserEntity? entity, string password) =>
        _hasher.VerifyForLogin(entity, password);

    public async Task<UserAvatarEntity?> GetAvatarAsync(string userId, CancellationToken ct) =>
        await _db.UserAvatars.FindAsync([userId], ct);

    public async Task<UserDto?> UpsertAvatarAsync(string userId, string contentType, byte[] content, CancellationToken ct)
    {
        var user = await _db.Users.FindAsync([userId], ct);
        if (user is null)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var avatar = await _db.UserAvatars.FindAsync([userId], ct);
        if (avatar is null)
        {
            avatar = new UserAvatarEntity { UserId = userId };
            _db.UserAvatars.Add(avatar);
        }

        avatar.ContentType = contentType;
        avatar.Content = content;
        avatar.UpdatedAt = now;
        user.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return MapToDto(user, avatar.UpdatedAt);
    }

    public async Task<bool> DeleteAvatarAsync(string userId, CancellationToken ct)
    {
        var avatar = await _db.UserAvatars.FindAsync([userId], ct);
        if (avatar is null)
        {
            return false;
        }

        _db.UserAvatars.Remove(avatar);
        var user = await _db.Users.FindAsync([userId], ct);
        if (user is not null)
        {
            user.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return true;
    }

    internal static UserDto MapToDto(UserEntity entity) => new(
        entity.UserId,
        entity.Email,
        entity.DisplayName,
        Enum.TryParse<UserRole>(entity.Role, true, out var role) ? role : UserRole.User,
        entity.Disabled,
        entity.CreatedAt,
        entity.UpdatedAt);

    private async Task<UserDto> MapToDtoAsync(UserEntity entity, CancellationToken ct)
    {
        var avatar = await _db.UserAvatars.FindAsync([entity.UserId], ct);
        var job = await _db.UserErasureJobs.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == entity.UserId, ct);
        return MapToDto(entity, avatar?.UpdatedAt) with
        { Erasure = job is null ? null : UserErasureService.Map(job, DateTimeOffset.UtcNow) };
    }

    private static UserDto MapToDto(UserEntity entity, DateTimeOffset? avatarUpdatedAt) => new(
        entity.UserId,
        entity.Email,
        entity.DisplayName,
        Enum.TryParse<UserRole>(entity.Role, true, out var role) ? role : UserRole.User,
        entity.Disabled,
        entity.CreatedAt,
        entity.UpdatedAt)
    { AvatarUpdatedAt = avatarUpdatedAt };

    private async Task EnsureNotRemovingLastEnabledAdminAsync(UserEntity entity, string nextRole, bool nextDisabled, bool deleting, CancellationToken ct)
    {
        var isCurrentlyEnabledAdmin = IsEnabledAdmin(entity.Role, entity.Disabled);
        var remainsEnabledAdmin = !deleting && IsEnabledAdmin(nextRole, nextDisabled);
        if (!isCurrentlyEnabledAdmin || remainsEnabledAdmin)
        {
            return;
        }

        var enabledAdminCount = await _db.Users.CountAsync(user => user.Role == UserRole.Admin.ToString() && !user.Disabled, ct);
        if (enabledAdminCount <= 1)
        {
            throw new InvalidOperationException("At least one enabled admin user must remain.");
        }
    }

    private static bool IsEnabledAdmin(string role, bool disabled) =>
        !disabled && string.Equals(role, UserRole.Admin.ToString(), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeEmail(string email) => IdentityInputPolicy.NormalizeEmail(email);
}
