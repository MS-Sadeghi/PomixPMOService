using IdentityManagementSystem.API.Data;
using IdentityManagementSystem.API.Models;
using IdentityManagementSystem.API.Models.ViewModels;
using IdentityManagementSystem.API.Services;
using IdentityManagementSystem.API.Services.SMS;
using IdentityManagementSystem.API.Services.SMS.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Data.SqlClient;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace IdentityManagementSystem.API.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        private readonly IdentityManagementSystemContext _context;
        private const string LockMessage = "5 بار تلاش ناموفق. حساب شما قفل شد لطفا با پشتیبانی فاوا تماس بگیرید.";
        private const string InvalidCredentialsMessage = "نام کاربری یا رمز عبور اشتباه است.";
        private static readonly object LoginOtpCreationLock = new();
        private readonly AccountPolicy _policy;
        private readonly TokenService _tokenService;
        private readonly IMemoryCache _memoryCache;
        private readonly IHostEnvironment _hostEnvironment;
        private readonly IServiceScopeFactory _serviceScopeFactory;
        private readonly ILogger<AuthController> _logger;

        public AuthController(
            IdentityManagementSystemContext context,
            TokenService tokenService,
            AccountPolicy policy,
            IMemoryCache memoryCache,
            IHostEnvironment hostEnvironment,
            IServiceScopeFactory serviceScopeFactory,
            ILogger<AuthController> logger)
        {
            _context = context;
            _tokenService = tokenService;
            _policy = policy;
            _memoryCache = memoryCache;
            _hostEnvironment = hostEnvironment;
            _serviceScopeFactory = serviceScopeFactory;
            _logger = logger;
        }

        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginViewModel loginViewModel)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var user = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.Username == loginViewModel.Username);

            if (user != null && _policy.DisabledAfterFailures(user)) return StatusCode(423, new { message = LockMessage });
            if (user == null || !await _policy.Available(user))
                return Unauthorized(new { message = InvalidCredentialsMessage });
            if (!BCrypt.Net.BCrypt.Verify(loginViewModel.Password, user.PasswordHash))
            {
                if (await _policy.Fail(user)) return StatusCode(423, new { message = LockMessage });
                return Unauthorized(new { message = InvalidCredentialsMessage });
            }
            LoginOtpChallenge? challenge = null;
            string? challengeKey = null;
            if (user.RequireLoginOtp)
            {
                if (!IsValidMobileNumber(user.MobileNumber))
                    return StatusCode(412, new { message = "شماره همراه حساب برای ورود دومرحله‌ای معتبر نیست. با پشتیبانی تماس بگیرید." });

                challengeKey = $"login-otp:{user.UserId}:{user.SecurityStamp}";
                string? code = null;
                lock (LoginOtpCreationLock)
                {
                    if (!_memoryCache.TryGetValue<LoginOtpChallenge>(challengeKey, out challenge) || challenge == null)
                    {
                        code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
                        challenge = new LoginOtpChallenge(BCrypt.Net.BCrypt.HashPassword(code));
                        _memoryCache.Set(challengeKey, challenge, TimeSpan.FromMinutes(5));
                    }
                }
                if (code != null)
                {
                    QueueAccountSms(new SendSmsViewModel
                    {
                        Mobile = user.MobileNumber!,
                        Text = $"کد تأیید ورود سامانه گزارش‌گیری ترددها: {code}\nاعتبار: ۵ دقیقه",
                        LogText = "ارسال کد تأیید ورود",
                        Area = "Security", Controller = "Account", Action = "Login", UserId = user.UserId
                    }, user.UserId, user.Username, HttpContext.Connection.RemoteIpAddress?.ToString(),
                        Request.Headers.UserAgent.ToString());
                    return StatusCode(412, new { message = "کد تأیید پیامک‌شده را وارد کنید." });
                }

                lock (challenge)
                {
                    if (challenge.Used || challenge.FailedAttempts >= 5)
                        return StatusCode(412, new { message = "برای دریافت کد تازه، پس از پایان اعتبار کد فعلی دوباره وارد شوید." });
                    if (!Regex.IsMatch(loginViewModel.LoginCode ?? "", "^[0-9]{6}$") ||
                        !BCrypt.Net.BCrypt.Verify(loginViewModel.LoginCode!, challenge.CodeHash))
                    {
                        if (!string.IsNullOrEmpty(loginViewModel.LoginCode)) challenge.FailedAttempts++;
                        return StatusCode(412, new { message = "کد تأیید پیامکی را بررسی کنید." });
                    }
                }
            }
            if (_policy.Expired(user))
            {
                if (string.IsNullOrWhiteSpace(loginViewModel.NewPassword) || loginViewModel.NewPassword != loginViewModel.Confirmation)
                    return StatusCode(428, new { message = "رمز جدید و تأیید آن را یکسان وارد کنید.", guidance = _policy.PasswordRenewalGuidance() });
                var error = await _policy.SetPassword(user, loginViewModel.NewPassword, false);
                if (error != null) return StatusCode(428, new { message = error, guidance = _policy.PasswordRenewalGuidance() });
                if (!ConsumeLoginChallenge(challenge, challengeKey)) return Unauthorized();
                if (await SaveLoginChanges(user.UserId) is { } conflict) return conflict;
                await LogAction(user.UserId, "ISMS_Renewal", user.Username, "Password renewed");
                return StatusCode(409, new { message = "رمز تغییر کرد. با رمز تازه وارد شوید." });
            }
            if (!ConsumeLoginChallenge(challenge, challengeKey)) return Unauthorized();
            user.AccessFailedCount = 0;
            user.LockedUntilUtc = null;
            // بروزرسانی آخرین ورود 
            user.LastLogin = DateTime.UtcNow;
            if (await SaveLoginChanges(user.UserId) is { } loginConflict) return loginConflict;

            // تولید توکن‌ها
            var tokens = await _tokenService.GenerateTokensAsync(user);
            await LogAction(user.UserId, "Login_Success", user.Username, "Password login");

            // خروجی شامل اطلاعات کاربر و توکن‌ها
            return Ok(new
            {
                user.UserId,
                user.Username,
                user.Name,
                user.LastName,
                Role = new
                {
                    user.Role.RoleId,
                    user.Role.RoleName
                },
                Tokens = tokens // اضافه کردن توکن‌ها
            });
        }

        private async Task<IActionResult?> SaveLoginChanges(long userId)
        {
            try
            {
                await _context.SaveChangesAsync();
                return null;
            }
            catch (DbUpdateConcurrencyException)
            {
                var latest = await _context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.UserId == userId);
                if (latest != null && _policy.DisabledAfterFailures(latest))
                    return StatusCode(423, new { message = LockMessage });
                return Unauthorized(new { message = "وضعیت حساب تغییر کرده است. دوباره وارد شوید." });
            }
        }

        private bool ConsumeLoginChallenge(LoginOtpChallenge? challenge, string? key)
        {
            if (challenge == null) return true;
            lock (challenge)
            {
                if (challenge.Used || challenge.FailedAttempts >= 5) return false;
                challenge.Used = true;
                _memoryCache.Remove(key!);
                return true;
            }
        }

        /// <summary>
        /// ورود یکپارچه از کارت سامانه در پورتال اینترانت: بلیت یک‌بارمصرف را از سرور به اینترانت می‌دهد، کاربر فعال را با همان نام کاربری
        /// (بدون حساسیت به بزرگی/کوچکی حروف) پیدا می‌کند و مثل ورود عادی توکن می‌دهد. نام کاربری این کاربر در اینترانت نگاشت می‌شود
        /// و این سامانه برای آن جدول یا تنظیم جدایی ندارد. خطاها پیام‌های مشخص و بدون جزئیات داخلی دارند.
        /// </summary>
        [HttpPost("sso")]
        [AllowAnonymous]
        public async Task<IActionResult> Sso([FromBody] SsoLoginViewModel model, [FromServices] IntranetSsoClient intranet)
        {
            if (!intranet.IsConfigured)
            {
                _logger.LogWarning("Intranet SSO is not configured; missing or invalid: {Missing}", string.Join(", ", intranet.MissingSettings()));
                return StatusCode(503, new { message = "ورود یکپارچه با اینترانت در این سامانه پیکربندی نشده است." });
            }
            if (!IntranetSsoClient.IsWellFormed(model?.Ticket))
                return BadRequest(new { message = "پیوند ورود معتبر نیست؛ دوباره از پورتال اینترانت روی کارت سامانه بزنید." });

            IntranetSsoIdentity? identity;
            try
            {
                identity = await intranet.RedeemAsync(model!.Ticket!, HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Intranet SSO redeem failed.");
                return StatusCode(502, new { message = "ارتباط با اینترانت برقرار نشد؛ کمی بعد دوباره تلاش کنید." });
            }
            if (identity == null)
                return Unauthorized(new { message = "پیوند ورود منقضی یا قبلاً استفاده شده است؛ دوباره از پورتال اینترانت روی کارت سامانه بزنید." });

            var username = identity.Username.Trim().ToLower();
            var matches = await _context.Users.Include(u => u.Role)
                .Where(u => u.IsActive && u.Username.ToLower() == username)
                .Take(2).ToListAsync();
            if (matches.Count != 1)
            {
                _logger.LogWarning("Intranet SSO: {Count} active users match intranet username {Username}.", matches.Count, identity.Username);
                return Unauthorized(new
                {
                    message = matches.Count == 0
                        ? $"برای نام کاربری «{identity.Username}» حساب فعالی در این سامانه ثبت نشده است. با مدیر سامانه تماس بگیرید."
                        : "بیش از یک حساب فعال با نام کاربری شما در این سامانه ثبت شده است. با مدیر سامانه تماس بگیرید."
                });
            }

            var user = matches[0];
            if (!await _policy.Available(user)) return Unauthorized();
            if (_policy.Expired(user))
                return StatusCode(428, new { message = "برای تغییر رمز عبور، از فرم ورود سامانه با رمز فعلی یا موقت وارد شوید." });
            if (user.RequireLoginOtp)
                return StatusCode(428, new { message = "برای ورود دومرحله‌ای از فرم ورود سامانه استفاده کنید." });
            user.LastLogin = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            var tokens = await _tokenService.GenerateTokensAsync(user, true);
            await LogAction(user.UserId, "Sso_Success", user.Username, $"Signed in through intranet SSO (intranet user {identity.Username})");

            return Ok(new
            {
                user.UserId,
                user.Username,
                user.Name,
                user.LastName,
                Role = new { user.Role.RoleId, user.Role.RoleName },
                Tokens = tokens
            });
        }

        [HttpPost("refresh")]
        [AllowAnonymous]
        public async Task<IActionResult> Refresh([FromBody] RefreshRequestViewModel model)
        {
            var refreshToken = await _tokenService.GetRefreshTokenAsync(model.RefreshToken);
            if (refreshToken == null)
                return Unauthorized("Refresh Token نامعتبر یا منقضی شده است.");

            var user = await _context.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.UserId == refreshToken.UserId);
            if (user == null || !await _policy.Available(user) || user.SecurityStamp != refreshToken.SecurityStamp ||
                _policy.Expired(user) || (refreshToken.IsSso && user.RequireLoginOtp)) return Unauthorized();

            object value = await _tokenService.RevokeRefreshTokenAsync(model.RefreshToken);
            var newTokens = await _tokenService.GenerateTokensAsync(user, refreshToken.IsSso);

            await LogAction(user.UserId, "Refresh_Success", user.Username, "Token refreshed");

            return Ok(new
            {
                Message = "توکن با موفقیت تمدید شد",
                Tokens = newTokens
            });
        }

        [HttpPost("register")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<ActionResult<UserViewModel>> Register(CreateUserViewModel viewModel)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            // بررسی تکراری بودن نام کاربری و کد ملی
            if (await _context.Users.AnyAsync(u => u.Username == viewModel.Username))
                return BadRequest("نام کاربری قبلاً ثبت شده است.");

            if (await _context.Users.AnyAsync(u => u.NationalId == viewModel.NationalId))
                return BadRequest("کد ملی قبلاً ثبت شده است.");

            // ساخت کاربر جدید
            var user = new User
            {
                NationalId = viewModel.NationalId,
                Username = viewModel.Username,
                
                Name = viewModel.Name,
                LastName = viewModel.LastName,
                MobileNumber = viewModel.MobileNumber,
                RoleId = viewModel.RoleId,
                CreatedAt = DateTime.Now,
                IsActive = true
            };

            if (_policy.UsernameError(user.Username) is string nameError) return BadRequest(new { message = nameError });
            if (await _policy.SetPassword(user, viewModel.Password, true) is string error) return BadRequest(new { message = error });
            _context.Users.Add(user);
            await _context.SaveChangesAsync(); // کاربر ثبت می‌شود

            // بارگذاری نقش با Include تا از NullReferenceException جلوگیری شود
            user = await _context.Users
                .Include(u => u.Role)
                .FirstOrDefaultAsync(u => u.UserId == user.UserId);

            if (user == null)
                return StatusCode(500, "خطا در ثبت کاربر.");

            // ثبت لاگ
            await LogAction(user.UserId, "Register_Success", user.Username, "User registered");

            // آماده‌سازی خروجی
            var result = new UserViewModel
            {
                UserId = user.UserId,
                NationalId = user.NationalId,
                Username = user.Username,
                Name = user.Name,
                LastName = user.LastName,
                Role = user.Role?.RoleName ?? "بدون نقش", // RoleName مستقیم از DB
                RoleId = user.RoleId,
                CreatedAt = user.CreatedAt,
                LastLogin = user.LastLogin,
                IsActive = user.IsActive,
                MobileNumber = user.MobileNumber
            };

            return CreatedAtAction(nameof(GetUsers), new { id = user.UserId }, result);
        }

        private bool IsAdmin()
        {
            var roleIdClaim = User.FindFirst("RoleId")?.Value;

            if (int.TryParse(roleIdClaim, out var roleId) && roleId == 3) return true;
            var roleName = User.FindFirst(ClaimTypes.Role)?.Value;
            return roleName == "ادمین";
        }


        [HttpGet("GetUsers")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<ActionResult<IEnumerable<UserViewModel>>> GetUsers()
        {
            if (!IsAdmin())
            {
                return Forbid();
            }
            var users = await _context.Users
                .Include(u => u.Role)
                .Select(u => new UserViewModel
                {
                    UserId = u.UserId,
                    NationalId = u.NationalId,
                    Username = u.Username,
                    Name = u.Name,
                    LastName = u.LastName,
                    Role = u.Role != null ? u.Role.RoleName : "بدون نقش",
                    RoleId = u.RoleId,
                    CreatedAt = u.CreatedAt,
                    LastLogin = u.LastLogin,
                    AccessFailedCount = u.AccessFailedCount,
                    MustChangePassword = u.ChangePasswordAtFirstLogin,
                    IsActive = u.IsActive,          //  اضافه شد تا وضعیت فعال/غیرفعال هم برگرده
                    MobileNumber = u.MobileNumber   //  اضافه شد برای نمایش شماره موبایل
                })
                .OrderByDescending(u => u.CreatedAt) //  اختیاری: کاربران جدیدتر اول بیایند
                .ToListAsync();

            return Ok(users);
        }

        [HttpPut("UpdateUser/{id}")]
        [HttpPost("UpdateUser/{id}")] // برای سرورهایی (IIS/WebDAV) که PUT را مسدود می‌کنند
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> UpdateUser(long id, [FromBody] UpdateUserRequest model)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
                return NotFound("کاربر یافت نشد.");

            if (!string.IsNullOrEmpty(model.Username) &&
                await _context.Users.AnyAsync(u => u.Username == model.Username && u.UserId != id))
                return Conflict(new { message = "این نام کاربری قبلاً برای کاربر دیگری ثبت شده است." });

            if (!string.IsNullOrEmpty(model.NationalId) &&
                await _context.Users.AnyAsync(u => u.NationalId == model.NationalId && u.UserId != id))
                return Conflict(new { message = "این کد ملی قبلاً برای کاربر دیگری ثبت شده است." });

            // فقط فیلدهایی که مقدار دارند را به‌روزرسانی کن
            if (!string.IsNullOrEmpty(model.Name))
                user.Name = model.Name;

            if (!string.IsNullOrEmpty(model.LastName))
                user.LastName = model.LastName;

            if (!string.IsNullOrEmpty(model.Username))
                {
                if (user.Username != model.Username && _policy.UsernameError(model.Username) is string nameError) return BadRequest(new { message = nameError });
                user.Username = model.Username;
            }

            if (!string.IsNullOrEmpty(model.NationalId))
                user.NationalId = model.NationalId;

            if (!string.IsNullOrEmpty(model.MobileNumber))
                user.MobileNumber = model.MobileNumber;

            if (model.RoleId.HasValue && model.RoleId.Value > 0 && user.RoleId != model.RoleId.Value)
            {
                user.RoleId = model.RoleId.Value;
                user.SecurityStamp = Guid.NewGuid();
                user.ChangePasswordAtFirstLogin = true;
            }

            // اگر رمز جدید فرستاده شده بود، بروزرسانی کن
            if (!string.IsNullOrEmpty(model.Password))
                {
                if (await _policy.SetPassword(user, model.Password, true) is string error) return BadRequest(new { message = error });
            }

            await _context.SaveChangesAsync();
            await LogAction(user.UserId, "UpdateUser_Success", user.Username, "User updated successfully");

            return Ok(new { success = true, message = "اطلاعات کاربر با موفقیت بروزرسانی شد." });
        }

        [HttpPost("ResetUser/{id:long}")]
        [Authorize(Policy = "AdminOnly")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ResetUser(long id)
        {
            if (!long.TryParse(User.FindFirstValue("UserId"), out var actorId) || actorId <= 0 || actorId == id)
                return Forbid();

            var user = await _context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.UserId == id);
            if (user == null)
                return NotFound(new { message = "کاربر یافت نشد." });
            _policy.SetDefaultResetPassword(user);

            var updated = new SqlParameter("@Updated", SqlDbType.Bit) { Direction = ParameterDirection.Output };
            await _context.Database.ExecuteSqlRawAsync(
                "EXEC Sec.ResetUsersDueToISMS @UserId, @ExpectedRowVersion, @PasswordHash, @PasswordHistory, @Now, @Updated OUTPUT",
                new SqlParameter("@UserId", SqlDbType.BigInt) { Value = id },
                new SqlParameter("@ExpectedRowVersion", SqlDbType.Binary, 8) { Value = user.AccountVersion },
                new SqlParameter("@PasswordHash", SqlDbType.NVarChar, 500) { Value = user.PasswordHash },
                new SqlParameter("@PasswordHistory", SqlDbType.NVarChar, -1) { Value = user.PasswordHistory },
                new SqlParameter("@Now", SqlDbType.DateTime2) { Value = user.LastPasswordChangeDate!.Value },
                updated);

            if (updated.Value is not true)
                return Conflict(new { message = "وضعیت حساب تغییر کرده است. دوباره تلاش کنید." });

            await LogAction(id, "ISMS_ResetUser", user.Username, $"Reset by user {actorId}");
            return Ok(new
            {
                success = true,
                message = $"حساب «{user.Username}» بازنشانی شد. رمز پیش‌فرض: {AccountPolicy.DefaultResetPassword} — کاربر باید در اولین ورود رمز جدیدی مطابق ISMS انتخاب کند."
            });
        }

        // 🔴 Soft Delete (غیرفعال کردن کاربر)
        [HttpDelete("SoftDeleteUser/{id}")]
        [HttpPost("SoftDeleteUser/{id}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> SoftDeleteUser(long id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
                return NotFound("کاربر یافت نشد.");

            if (!user.IsActive)
                return BadRequest("کاربر از قبل غیرفعال است.");

            user.IsActive = false;
            user.SecurityStamp = Guid.NewGuid();
            await _context.SaveChangesAsync();
            await LogAction(user.UserId, "SoftDeleteUser", user.Username, "User deactivated");

            return Ok("کاربر با موفقیت غیرفعال شد.");
        }

        // 🟢 فعال‌سازی مجدد کاربر
        [HttpPost("RestoreUser/{id}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> RestoreUser(long id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
                return NotFound("کاربر یافت نشد.");

            if (user.IsActive)
                return BadRequest("کاربر از قبل فعال است.");
            if (_policy.DisabledAfterFailures(user))
                return Conflict(new { message = "برای رفع قفل حساب از Reset User استفاده کنید." });

            user.IsActive = true;
            user.PolicyStartUtc = DateTime.UtcNow;
            user.SecurityStamp = Guid.NewGuid();
            user.LockedUntilUtc = null;
            user.AccessFailedCount = 0;
            await _context.SaveChangesAsync();
            await LogAction(user.UserId, "RestoreUser", user.Username, "User restored");

            return Ok("کاربر با موفقیت فعال شد.");
        }

        // ⚫ حذف واقعی از دیتابیس (اختیاری)
        [HttpDelete("HardDeleteUser/{id}")]
        [HttpPost("HardDeleteUser/{id}")]
        [Authorize(Policy = "AdminOnly")]
        public async Task<IActionResult> HardDeleteUser(long id)
        {
            var user = await _context.Users.FindAsync(id);
            if (user == null)
                return NotFound("کاربر یافت نشد.");

            _context.Users.Remove(user);
            await _context.SaveChangesAsync();

            await LogAction(user.UserId, "HardDeleteUser", user.Username, "User permanently deleted");

            return Ok("کاربر به صورت دائم حذف شد.");
        }


        [HttpPost("grant-access")]
        [Authorize(Policy = "CanManageAccess")]
        public async Task<IActionResult> GrantAccess([FromBody] GrantAccessViewModel model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var user = await _context.Users.FindAsync(model.UserId);
            if (user == null)
                return NotFound("کاربر یافت نشد.");

            var callerUserId = long.Parse(User.FindFirst("UserId")?.Value ?? "0");
            if (callerUserId == 0)
                return Unauthorized("کاربر شناسایی نشد.");

            var isAdmin = await _context.UserAccesses
                .AnyAsync(ua => ua.UserId == callerUserId && ua.Permission == "CanManageAccess");
            if (!isAdmin)
                return Forbid("شما دسترسی لازم برای مدیریت دسترسی‌ها را ندارید.");

            if (await _context.UserAccesses.AnyAsync(ua => ua.UserId == model.UserId && ua.Permission == model.Permission))
                return BadRequest("این دسترسی قبلاً برای کاربر ثبت شده است.");

            var userAccess = new UserAccess
            {
                UserId = (int)model.UserId,
                Permission = model.Permission
            };
            _context.UserAccesses.Add(userAccess);
            await _context.SaveChangesAsync();

            await LogAction(model.UserId, "GrantAccess_Success", user.Username, $"Permission {model.Permission} granted");
            return Ok($"دسترسی {model.Permission} به کاربر {user.Username} اعطا شد.");
        }

        [HttpDelete("revoke-access")]
        [Authorize(Policy = "CanManageAccess")]
        public async Task<IActionResult> RevokeAccess([FromBody] GrantAccessViewModel model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var callerUserId = long.Parse(User.FindFirst("UserId")?.Value ?? "0");
            if (callerUserId == 0)
                return Unauthorized("کاربر شناسایی نشد.");

            var isAdmin = await _context.UserAccesses
                .AnyAsync(ua => ua.UserId == callerUserId && ua.Permission == "CanManageAccess");
            if (!isAdmin)
                return Forbid("شما دسترسی لازم برای مدیریت دسترسی‌ها را ندارید.");

            var userAccess = await _context.UserAccesses
                .FirstOrDefaultAsync(ua => ua.UserId == model.UserId && ua.Permission == model.Permission);
            if (userAccess == null)
                return NotFound("دسترسی یافت نشد.");

            _context.UserAccesses.Remove(userAccess);
            await _context.SaveChangesAsync();

            var user = await _context.Users.FindAsync(model.UserId);
            await LogAction(model.UserId, "RevokeAccess_Success", user?.Username ?? "Unknown", $"Permission {model.Permission} revoked");
            return Ok($"دسترسی {model.Permission} از کاربر {user?.Username ?? "Unknown"} حذف شد.");
        }

        [HttpPost("refresh/revoke")]
        [Authorize]
        public async Task<IActionResult> RevokeRefreshToken([FromBody] RefreshRequestViewModel model)
        {
            if (string.IsNullOrEmpty(model.RefreshToken))
                return BadRequest("Refresh Token ارائه نشده است.");

            var result = await _tokenService.RevokeRefreshTokenAsync(model.RefreshToken);
            return Ok(result);
        }

        [HttpPost("revoke-all")]
        [Authorize]
        public async Task<IActionResult> RevokeAllRefreshTokens([FromBody] RevokeAllRequestViewModel model)
        {
            var result = await _tokenService.RevokeAllRefreshTokensAsync(model.UserId);
            return Ok(result);
        }

        public class RevokeAllRequestViewModel
        {
            public long UserId { get; set; }
        }

        [HttpPost("ChangePassword")]
        [Authorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordViewModel model)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var userIdClaim = User.FindFirst("UserId")?.Value;
            if (string.IsNullOrEmpty(userIdClaim) || !long.TryParse(userIdClaim, out var userId))
                return Unauthorized("کاربر شناسایی نشد.");

            var user = await _context.Users.FirstOrDefaultAsync(u => u.UserId == userId);
            if (user == null)
                return NotFound("کاربر یافت نشد.");

            if (!BCrypt.Net.BCrypt.Verify(model.CurrentPassword, user.PasswordHash))
                return BadRequest("رمز عبور فعلی اشتباه است.");

            if (await _policy.SetPassword(user, model.NewPassword, false) is string error) return BadRequest(new { message = error });
            await _context.SaveChangesAsync();

            await LogAction(userId, "ChangePassword_Success", user.Username, "Password changed successfully");
            return Ok("رمز عبور با موفقیت تغییر کرد.");
        }

        [HttpPost("forgot-password/start")]
        [AllowAnonymous]
        public async Task<IActionResult> StartForgotPassword([FromBody] ForgotPasswordStartViewModel model)
        {
            if (!ModelState.IsValid || !IsValidNationalId(model.NationalId) || !IsValidMobileNumber(model.MobileNumber))
                return BadRequest(new { message = "اطلاعات وارد شده معتبر نیست." });

            var cacheKey = BuildForgotPasswordIdentityKey(model.NationalId, model.MobileNumber);
            if (_memoryCache.TryGetValue<DateTimeOffset>($"{cacheKey}:cooldown", out _))
            {
                if (_memoryCache.TryGetValue<ForgotPasswordOtpState>(cacheKey, out var pendingState) &&
                    pendingState is not null &&
                    pendingState.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    var remainingSeconds = Math.Max(1, (int)(pendingState.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds);
                    return Ok(new { message = "کد تأیید قبلاً ارسال شده است.", expiresInSeconds = remainingSeconds });
                }

                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "برای ارسال مجدد کد کمی صبر کنید." });
            }

            User? user;
            try
            {
                user = await _context.Users.FirstOrDefaultAsync(u =>
                    u.NationalId == model.NationalId &&
                    u.MobileNumber == model.MobileNumber &&
                    u.IsActive);
            }
            catch (DbException ex)
            {
                _logger.LogError(ex, "Forgot password start failed because database connection/query failed.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "در حال حاضر اتصال به پایگاه داده برقرار نیست. لطفاً تنظیمات سرور را بررسی کنید." });
            }

            _memoryCache.Set($"{cacheKey}:cooldown", DateTimeOffset.UtcNow, TimeSpan.FromSeconds(60));

            if (user != null)
            {
                var code = RandomNumberGenerator.GetInt32(10000, 100000).ToString();
                if (_hostEnvironment.IsDevelopment())
                {
                    var debugMessage = $"ForgotPassword OTP for {model.NationalId}/{model.MobileNumber}: {code}";
                    Console.WriteLine(debugMessage);
                    Debug.WriteLine(debugMessage);
                }

                var smsText = $"کد تأیید بازنشانی رمز عبور سامانه جامع گزارش‌گیری ترددها: {code}\nاعتبار: ۵ دقیقه";
                var smsModel = new SendSmsViewModel
                {
                    Mobile = user.MobileNumber!,
                    Text = smsText,
                    LogText = "ارسال کد تأیید بازنشانی رمز عبور",
                    Area = "Security",
                    Controller = "Account",
                    Action = "ForgotPassword",
                    UserId = user.UserId
                };

                var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString();
                var userAgent = Request.Headers["User-Agent"].ToString();

                _memoryCache.Set(cacheKey, new ForgotPasswordOtpState
                {
                    UserId = user.UserId,
                    SecurityStamp = user.SecurityStamp,
                    CodeHash = BCrypt.Net.BCrypt.HashPassword(code),
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                    FailedAttempts = 0
                }, TimeSpan.FromMinutes(5));

                QueueAccountSms(smsModel, user.UserId, user.Username, ipAddress, userAgent);
                QueueUserLog(user.UserId, "ForgotPassword_Code_Generated", user.Username, "Password reset code generated", ipAddress, userAgent);
            }
            else
            {
                return BadRequest("کد ملی یا شماره موبایل اشتباه است");
            }

            return Ok(new { message = "در صورت تطابق اطلاعات، کد تأیید ارسال می‌شود.", expiresInSeconds = 300 });
        }

        [HttpPost("forgot-password/verify")]
        [AllowAnonymous]
        public async Task<IActionResult> VerifyForgotPasswordCode([FromBody] ForgotPasswordVerifyViewModel model)
        {
            if (!ModelState.IsValid || !IsValidNationalId(model.NationalId) || !IsValidMobileNumber(model.MobileNumber) || !Regex.IsMatch(model.Code ?? "", "^\\d{5}$"))
                return BadRequest(new { message = "کد تأیید معتبر نیست." });

            var cacheKey = BuildForgotPasswordIdentityKey(model.NationalId, model.MobileNumber);
            if (!_memoryCache.TryGetValue<ForgotPasswordOtpState>(cacheKey, out var state) || state.ExpiresAt < DateTimeOffset.UtcNow)
                return BadRequest(new { message = "کد تأیید نامعتبر یا منقضی شده است." });

            var user = await _context.Users.FindAsync(state.UserId);
            if (user == null || !user.IsActive || user.SecurityStamp != state.SecurityStamp)
            {
                _memoryCache.Remove(cacheKey);
                return BadRequest(new { message = "کد تأیید نامعتبر یا منقضی شده است." });
            }

            if (state.FailedAttempts >= 5)
            {
                _memoryCache.Remove(cacheKey);
                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "تعداد تلاش‌ها بیش از حد مجاز است. دوباره درخواست کد دهید." });
            }

            if (!BCrypt.Net.BCrypt.Verify(model.Code, state.CodeHash))
            {
                state.FailedAttempts++;
                _memoryCache.Set(cacheKey, state, state.ExpiresAt);
                return BadRequest(new { message = "کد تأیید نامعتبر یا منقضی شده است." });
            }

            var resetToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            _memoryCache.Set(BuildForgotPasswordResetKey(resetToken),
                new ForgotPasswordResetGrant(state.UserId, state.SecurityStamp), TimeSpan.FromMinutes(10));
            _memoryCache.Remove(cacheKey);

            await LogAction(state.UserId, "ForgotPassword_Code_Verified", user.Username, "Password reset code verified");

            return Ok(new { message = "کد تأیید شد.", resetToken });
        }

        [HttpPost("forgot-password/reset")]
        [AllowAnonymous]
        public async Task<IActionResult> ResetForgotPassword([FromBody] ForgotPasswordResetViewModel model)
        {
            if (!ModelState.IsValid || model.NewPassword != model.ConfirmNewPassword)
                return BadRequest(new { message = "رمز عبور جدید معتبر نیست یا با تأیید آن یکسان نیست." });

            var resetKey = BuildForgotPasswordResetKey(model.ResetToken);
            if (!_memoryCache.TryGetValue<ForgotPasswordResetGrant>(resetKey, out var grant) || grant == null)
                return BadRequest(new { message = "نشست بازنشانی نامعتبر یا منقضی شده است." });

            var user = await _context.Users.FirstOrDefaultAsync(u =>
                u.UserId == grant.UserId && u.IsActive && u.SecurityStamp == grant.SecurityStamp);
            if (user == null)
                return BadRequest(new { message = "نشست بازنشانی نامعتبر یا منقضی شده است." });

            if (await _policy.SetPassword(user, model.NewPassword, false) is string error) return BadRequest(new { message = error });
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict(new { message = "وضعیت حساب تغییر کرده است. دوباره کد تأیید بگیرید." });
            }
            _memoryCache.Remove(resetKey);

            await LogAction(user.UserId, "ForgotPassword_Reset_Success", user.Username, "Password reset successfully");
            return Ok(new { message = "رمز عبور با موفقیت تغییر کرد." });
        }

        [HttpGet("GetCurrentUser")]
        [Authorize]
        public async Task<IActionResult> GetCurrentUser()
        {
            try
            {
                var userIdClaim = User.FindFirst("UserId")?.Value;
                if (string.IsNullOrEmpty(userIdClaim) || !long.TryParse(userIdClaim, out var userId))
                {
                    return Unauthorized("کاربر شناسایی نشد.");
                }

                var user = await _context.Users
                    .Include(u => u.Role)
                    .FirstOrDefaultAsync(u => u.UserId == userId);

                if (user == null)
                {
                    return NotFound("کاربر یافت نشد.");
                }

                var userInfo = new
                {
                    user.UserId,
                    user.Username,
                    user.Name,
                    user.LastName,
                    PasswordDaysLeft = (int)Math.Ceiling((_policy.ExpiresAt(user) - DateTime.UtcNow).TotalDays),
                    Role = user.Role?.RoleName ?? "بدون نقش"
                };

                return Ok(userInfo);
            }
            catch (Exception ex)
            {
                await LogAction(0, "GetCurrentUser_Error", null, ex.Message);
                return StatusCode(500, new { message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpGet("GetRoles")]
        public async Task<IActionResult> GetRoles()
        {
            try
            {
                var roles = await _context.Roles.Where(r => r.IsActive)
                    .Select(r => new
                    {
                        roleId = r.RoleId,
                        roleName = r.RoleName
                    })
                    .ToListAsync();

                return Ok(roles);
            }
            catch (Exception)
            {
                return StatusCode(500, new { message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        private async Task LogAction(long userId, string action, string? username, string result)
        {
            if (userId <= 0)
                return;

            try
            {
                _context.UserLogs.Add(new UserLog
                {
                    UserId = userId,
                    Action = action,
                    Description = $"Username={username}, Result={result}",
                    ActionTime = DateTime.UtcNow,
                    IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
                    UserAgent = Request.Headers["User-Agent"].ToString()
                });
                await _context.SaveChangesAsync();
            }
            catch (Exception)
            {
            }
        }

        private void QueueAccountSms(SendSmsViewModel smsModel, long userId, string username, string? ipAddress, string userAgent)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _serviceScopeFactory.CreateScope();
                    var sendSmsService = scope.ServiceProvider.GetRequiredService<SendSmsService>();
                    var smsSent = await sendSmsService.SendSmsAsync(smsModel);

                    if (!smsSent)
                    {
                        var context = scope.ServiceProvider.GetRequiredService<IdentityManagementSystemContext>();
                        context.UserLogs.Add(new UserLog
                        {
                            UserId = userId,
                            Action = $"{smsModel.Action}_Code_Send_Failed",
                            Description = $"Username={username}, Result=Verification code SMS failed",
                            ActionResult = false,
                            LogLevel = "ERROR",
                            ActionTime = DateTime.UtcNow,
                            IpAddress = ipAddress,
                            UserAgent = userAgent
                        });
                        await context.SaveChangesAsync();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Verification SMS background send failed for user {UserId}", userId);
                }
            });
        }

        private void QueueUserLog(long userId, string action, string? username, string result, string? ipAddress, string userAgent)
        {
            if (userId <= 0)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _serviceScopeFactory.CreateScope();
                    var context = scope.ServiceProvider.GetRequiredService<IdentityManagementSystemContext>();
                    context.UserLogs.Add(new UserLog
                    {
                        UserId = userId,
                        Action = action,
                        Description = $"Username={username}, Result={result}",
                        ActionTime = DateTime.UtcNow,
                        IpAddress = ipAddress,
                        UserAgent = userAgent
                    });
                    await context.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Forgot password background log failed for user {UserId}", userId);
                }
            });
        }

        private static string BuildForgotPasswordIdentityKey(string nationalId, string mobileNumber)
            => $"forgot-password:{nationalId}:{mobileNumber}";

        private static string BuildForgotPasswordResetKey(string resetToken)
            => $"forgot-password:reset:{resetToken}";

        private static bool IsValidNationalId(string? nationalId)
            => !string.IsNullOrWhiteSpace(nationalId) && Regex.IsMatch(nationalId, "^\\d{10}$");

        private static bool IsValidMobileNumber(string? mobileNumber)
            => !string.IsNullOrWhiteSpace(mobileNumber) && Regex.IsMatch(mobileNumber, "^09\\d{9}$");

    }

    public class RefreshRequestViewModel
    {
        public string RefreshToken { get; set; } = string.Empty;
    }

    public class ChangePasswordViewModel
    {
        public string? CurrentPassword { get; set; }
        public string? NewPassword { get; set; }
        public string? ConfirmNewPassword { get; set; }
    }

    public class ForgotPasswordStartViewModel
    {
        [Required(ErrorMessage = "کد ملی الزامی است.")]
        [RegularExpression("^\\d{10}$", ErrorMessage = "کد ملی باید ۱۰ رقم باشد.")]
        public string NationalId { get; set; } = string.Empty;

        [Required(ErrorMessage = "شماره همراه الزامی است.")]
        [RegularExpression("^09\\d{9}$", ErrorMessage = "شماره همراه باید با 09 شروع شود و ۱۱ رقم باشد.")]
        public string MobileNumber { get; set; } = string.Empty;
    }

    public class ForgotPasswordVerifyViewModel : ForgotPasswordStartViewModel
    {
        [Required(ErrorMessage = "کد تأیید الزامی است.")]
        [RegularExpression("^\\d{5}$", ErrorMessage = "کد تأیید باید ۵ رقم باشد.")]
        public string Code { get; set; } = string.Empty;
    }

    public class ForgotPasswordResetViewModel
    {
        [Required(ErrorMessage = "نشست بازنشانی نامعتبر است.")]
        public string ResetToken { get; set; } = string.Empty;

        [Required(ErrorMessage = "رمز عبور جدید الزامی است.")]

        public string NewPassword { get; set; } = string.Empty;

        [Required(ErrorMessage = "تأیید رمز عبور الزامی است.")]
        [Compare(nameof(NewPassword), ErrorMessage = "رمز عبور و تأیید آن یکسان نیستند.")]
        public string ConfirmNewPassword { get; set; } = string.Empty;
    }

    internal sealed class ForgotPasswordOtpState
    {
        public long UserId { get; set; }
        public Guid SecurityStamp { get; set; }
        public string CodeHash { get; set; } = string.Empty;
        public DateTimeOffset ExpiresAt { get; set; }
        public int FailedAttempts { get; set; }
    }

    internal sealed record ForgotPasswordResetGrant(long UserId, Guid SecurityStamp);

    internal sealed class LoginOtpChallenge(string codeHash)
    {
        public string CodeHash { get; } = codeHash;
        public int FailedAttempts { get; set; }
        public bool Used { get; set; }
    }
}
