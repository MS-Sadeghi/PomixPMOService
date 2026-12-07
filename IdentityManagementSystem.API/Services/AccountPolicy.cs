using IdentityManagementSystem.API.Data;
using IdentityManagementSystem.API.Models;
using ISMSControlsValidator.Facades;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace IdentityManagementSystem.API.Services;

public sealed class AccountPolicy(IConfiguration config, IdentityManagementSystemContext db)
{
    public const string DefaultResetPassword = "Pmo@1234";
    private readonly PolicyFacade rules = new(new IsmsConfiguration(config.GetRequiredSection("IsmsSettings")));
    private readonly IConfigurationSection usernameSettings = config.GetRequiredSection("IsmsSettings:UsernamePolicySettings");
    private bool Admin(User u) => u.RoleId == 3 || u.Role?.RoleName == "ادمین";

    public string[] PasswordRenewalGuidance()
    {
        var policy = rules.PasswordPolicies.GetPasswordPolicies();
        var characters = new List<string> { "حداقل یک عدد" };
        if (policy.RequireUppercase) characters.Add($"حداقل {policy.UppercaseLen} حرف بزرگ");
        if (policy.RequireLowercase) characters.Add($"حداقل {policy.LowercaseLen} حرف کوچک");
        if (policy.RequireSpecialCharacter) characters.Add($"حداقل {policy.SpecialCharacterLen} نویسهٔ ویژه");

        return [
            $"حداقل طول رمز برای کاربر عادی {policy.MinPasswordLengthForGeneralUsers} و برای مدیر {policy.MinPasswordLengthForAdminUsers} نویسه است.",
            $"رمز باید شامل {string.Join("، ", characters)} باشد.",
            policy.EnablePasswordHistoryChecking
                ? $"رمز جدید باید با رمز فعلی و {policy.UniqueInHistoryCount} رمز قبلی متفاوت باشد."
                : "رمز جدید باید با رمز فعلی متفاوت باشد."
        ];
    }
    public bool Expired(User u) => u.ChangePasswordAtFirstLogin || ExpiresAt(u) <= DateTime.UtcNow;
    public DateTime ExpiresAt(User u)
    {
        var p = rules.PasswordPolicies.GetPasswordPolicies();
        return (u.LastPasswordChangeDate ?? u.PolicyStartUtc)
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

    public bool DisabledAfterFailures(User u) =>
        !u.IsActive && u.AccessFailedCount >= rules.AccountPolicies.GetAccountPolicies().FailedLoginLimit;
    public async Task<bool> Fail(User u)
    {
        var settings = rules.AccountPolicies.GetAccountPolicies();
        var now = DateTime.UtcNow;
        var lockedUntil = now.AddMinutes(settings.LockoutDurationInMinutes);
        bool locked = false;
        var limit = settings.FailedLoginLimit;
        var stamp = Guid.NewGuid();
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        var changed = await db.Users.Where(x => x.UserId == u.UserId && x.IsActive && x.PasswordHash == u.PasswordHash &&
            (x.LockedUntilUtc == null || x.LockedUntilUtc <= now))
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.IsActive, x => x.AccessFailedCount + 1 < limit)
                .SetProperty(x => x.LockedUntilUtc, x => x.AccessFailedCount + 1 >= limit
                    ? (DateTime?)lockedUntil : x.LockedUntilUtc)
                .SetProperty(x => x.SecurityStamp, x => x.AccessFailedCount + 1 >= limit ? stamp : x.SecurityStamp)
                .SetProperty(x => x.AccessFailedCount, x => x.AccessFailedCount + 1 >= limit ? limit : x.AccessFailedCount + 1));
        if (changed > 0)
        {
            locked = await db.Users.AnyAsync(x => x.UserId == u.UserId && x.SecurityStamp == stamp);
            db.Set<UserLog>().Add(new UserLog { UserId = u.UserId, Action = locked ? "ISMS_Lockout" : "Login_Failed",
                ActionResult = false, LogLevel = "Warning" });
            await db.SaveChangesAsync();
        }
        else
        {
            locked = await db.Users.AnyAsync(x => x.UserId == u.UserId && !x.IsActive && x.AccessFailedCount >= limit);
        }
        if (tx != null) await tx.CommitAsync();
        return locked;
    }

    public string? UsernameError(string name)
    {
        var forbidden = (usernameSettings.GetSection("DisallowedUsernames").Get<string[]>() ?? [])
            .FirstOrDefault(word => !string.IsNullOrWhiteSpace(word) && name.Contains(word, StringComparison.OrdinalIgnoreCase));
        return forbidden != null
            ? $"نام کاربری حاوی «{forbidden}» مجاز نیست."
            : rules.UsernamePolicies.ValidateUsername(name).FirstOrDefault()?.ErrorText;
    }

    public void SetDefaultResetPassword(User user)
    {
        var limit = rules.PasswordPolicies.GetPasswordPolicies().UniqueInHistoryCount;
        var previous = PreviousHashes(user, limit);
        // A repeated reset should preserve the history of the user's chosen passwords.
        if (string.IsNullOrEmpty(user.PasswordHash) || !BCrypt.Net.BCrypt.Verify(DefaultResetPassword, user.PasswordHash))
            SaveHistory(user, previous, limit);
        ApplyPassword(user, BCrypt.Net.BCrypt.HashPassword(DefaultResetPassword), temporary: true);
    }

    public async Task<string?> SetPassword(User u, string password, bool temporary)
    {
        if (string.IsNullOrWhiteSpace(password) || System.Text.Encoding.UTF8.GetByteCount(password) > 72)
            return "رمز باید بین ۱ تا ۷۲ بایت باشد.";
        var p = rules.PasswordPolicies.GetPasswordPolicies();
        var admin = u.RoleId == 3 || (u.Role?.RoleId == u.RoleId
            ? Admin(u)
            : await db.Roles.AnyAsync(r => r.RoleId == u.RoleId && r.RoleName == "ادمین"));
        if (p.DisallowedPasswords.Contains(password, StringComparer.OrdinalIgnoreCase)) return "این رمز مجاز نیست.";
        if (!password.Any(char.IsDigit)) return "رمز عبور باید حداقل یک عدد داشته باشد.";
        if (!string.IsNullOrEmpty(u.Username) && password.Contains(u.Username, StringComparison.OrdinalIgnoreCase))
            return "رمز عبور نباید حاوی نام کاربری باشد.";
        var hash = BCrypt.Net.BCrypt.HashPassword(password);
        var errors = rules.PasswordPolicies.ValidatePassword(admin, u.Username, password, hash, DateTime.Now, "[]");
        if (errors.Count != 0) return string.Join(" ", errors.Select(e => e.ErrorText));
        var previous = PreviousHashes(u, p.UniqueInHistoryCount);
        if ((!string.IsNullOrEmpty(u.PasswordHash) && BCrypt.Net.BCrypt.Verify(password, u.PasswordHash)) ||
            (p.EnablePasswordHistoryChecking && previous.Any(h => BCrypt.Net.BCrypt.Verify(password, h))))
            return "این رمز اخیراً استفاده شده است.";
        SaveHistory(u, previous, p.UniqueInHistoryCount);
        ApplyPassword(u, hash, temporary);
        return null;
    }

    private static List<string> PreviousHashes(User user, int limit) =>
        (JsonSerializer.Deserialize<List<string>>(user.PasswordHistory) ?? [])
            .Where(hash => !string.IsNullOrEmpty(hash)).Take(limit).ToList();

    private static void SaveHistory(User user, List<string> previous, int limit) =>
        user.PasswordHistory = JsonSerializer.Serialize(previous.Prepend(user.PasswordHash)
            .Where(hash => !string.IsNullOrEmpty(hash)).Take(limit));

    private static void ApplyPassword(User u, string hash, bool temporary)
    {
        u.PasswordHash = hash;
        u.LastPasswordChangeDate = DateTime.UtcNow;
        u.SecurityStamp = Guid.NewGuid();
        u.ChangePasswordAtFirstLogin = temporary;
        if (u.IsActive)
        {
            u.LockedUntilUtc = null;
            u.AccessFailedCount = 0;
        }
    }
}
