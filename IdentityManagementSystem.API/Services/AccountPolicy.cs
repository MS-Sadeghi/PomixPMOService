using IdentityManagementSystem.API.Data;
using IdentityManagementSystem.API.Models;
using ISMSControlsValidator.Facades;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace IdentityManagementSystem.API.Services;

public sealed class AccountPolicy(IConfiguration config, IdentityManagementSystemContext db)
{
    private readonly PolicyFacade rules = new(new IsmsConfiguration(config.GetRequiredSection("IsmsSettings")));
    private bool Admin(User u) => u.RoleId == 3 || u.Role?.RoleName == "ادمین";

    public string Guidance(User u) => string.Join(" ", rules.PasswordPolicies.GetPasswordPolicyMessages(Admin(u)).Messages);
    public bool Expired(User u) => u.MustChangePassword || ExpiresAt(u) <= DateTime.UtcNow;
    public DateTime ExpiresAt(User u)
    {
        var p = rules.PasswordPolicies.GetPasswordPolicies();
        return (u.LastPasswordChangeUtc ?? u.PolicyStartUtc)
            .AddDays(Admin(u) ? p.AdminPasswordChangeDuration : p.UserPasswordChangeDuration);
    }

    public async Task<bool> Available(User u)
    {
        if (!u.IsActive || u.LockedUntilUtc > DateTime.UtcNow) return false;
        var last = u.LastLogin > u.PolicyStartUtc ? u.LastLogin.Value : u.PolicyStartUtc;
        if (!rules.AccountPolicies.IsAccountInactive(Admin(u), DateTime.SpecifyKind(last, DateTimeKind.Utc).ToLocalTime())) return true;
        db.Set<UserLog>().Add(new UserLog { UserId = u.UserId, Action = "ISMS_Inactive", ActionResult = false, LogLevel = "Warning" });
        u.IsActive = false;
        u.SecurityStamp = Guid.NewGuid();
        await db.SaveChangesAsync();
        return false;
    }

    public async Task Fail(User u)
    {
        var settings = rules.AccountPolicies.GetAccountPolicies();
        var now = DateTime.UtcNow;
        var until = now.AddMinutes(settings.LockoutDurationInMinutes);
        var limit = settings.FailedLoginLimit;
        var stamp = Guid.NewGuid();
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        var changed = await db.Users.Where(x => x.UserId == u.UserId && x.IsActive &&
            (x.LockedUntilUtc == null || x.LockedUntilUtc <= now))
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.LockedUntilUtc, x => x.FailedLoginAttempts + 1 >= limit ? until : x.LockedUntilUtc)
                .SetProperty(x => x.SecurityStamp, x => x.FailedLoginAttempts + 1 >= limit ? stamp : x.SecurityStamp)
                .SetProperty(x => x.FailedLoginAttempts, x => x.FailedLoginAttempts + 1 >= limit ? 0 : x.FailedLoginAttempts + 1));
        if (changed > 0)
        {
            var locked = await db.Users.AnyAsync(x => x.UserId == u.UserId && x.SecurityStamp == stamp);
            db.Set<UserLog>().Add(new UserLog { UserId = u.UserId, Action = locked ? "ISMS_Lockout" : "Login_Failed",
                ActionResult = false, LogLevel = "Warning" });
            await db.SaveChangesAsync();
        }
        if (tx != null) await tx.CommitAsync();
    }

    public string? UsernameError(string name) =>
        rules.UsernamePolicies.ValidateUsername(name).FirstOrDefault()?.ErrorText;

    public async Task<string?> SetPassword(User u, string password, bool temporary)
    {
        if (string.IsNullOrWhiteSpace(password) || System.Text.Encoding.UTF8.GetByteCount(password) > 72)
            return "رمز باید بین ۱ تا ۷۲ بایت باشد.";
        var p = rules.PasswordPolicies.GetPasswordPolicies();
        var admin = u.RoleId == 3 || await db.Roles.AnyAsync(r => r.RoleId == u.RoleId && r.RoleName == "ادمین");
        if (p.DisallowedPasswords.Contains(password, StringComparer.OrdinalIgnoreCase)) return "این رمز مجاز نیست.";
        var hash = BCrypt.Net.BCrypt.HashPassword(password);
        var errors = rules.PasswordPolicies.ValidatePassword(admin, u.Username, password, hash, DateTime.Now, "[]");
        if (errors.Count != 0) return string.Join(" ", errors.Select(e => e.ErrorText));
        var previous = (JsonSerializer.Deserialize<List<string>>(u.PasswordHistory) ?? [])
            .Prepend(u.PasswordHash).Where(h => !string.IsNullOrEmpty(h)).Distinct().Take(p.UniqueInHistoryCount).ToList();
        if (p.EnablePasswordHistoryChecking && previous.Any(h => BCrypt.Net.BCrypt.Verify(password, h)))
            return "این رمز اخیراً استفاده شده است.";
        u.PasswordHistory = JsonSerializer.Serialize(previous.Take(Math.Max(0, p.UniqueInHistoryCount - 1)));
        u.PasswordHash = hash;
        u.LastPasswordChangeUtc = DateTime.UtcNow;
        u.SecurityStamp = Guid.NewGuid();
        u.MustChangePassword = temporary;
        u.LockedUntilUtc = null;
        u.FailedLoginAttempts = 0;
        return null;
    }
}