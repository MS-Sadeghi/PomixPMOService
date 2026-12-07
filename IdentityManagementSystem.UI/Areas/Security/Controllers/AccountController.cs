using DNTCaptcha.Core;
using IdentityManagementSystem.UI.Areas.Security.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace IdentityManagementSystem.UI.Areas.Security.Controllers
{
    [Area("Security")]
    public class AccountController : Controller
    {
        private readonly IDNTCaptchaValidatorService _captchaValidatorService;
        private readonly HttpClient _client;

        public AccountController(
            IHttpClientFactory httpClientFactory,
            IDNTCaptchaValidatorService captchaValidatorService)
        {
            _client = httpClientFactory.CreateClient("PomixApi");
            _captchaValidatorService = captchaValidatorService ?? throw new ArgumentNullException(nameof(captchaValidatorService));
        }

        private bool IsAdmin()
        {
            return HttpContext.Session.GetString("UserRoleId") == "3"
                || HttpContext.Session.GetString("UserRole") == "ادمین";
        }

        // پیام خطای واقعی API را به کاربر نشان می‌دهد تا علت (نشست منقضی، نبود دسترسی، داده تکراری و ...) معلوم باشد
        private string ApiFailureMessage(System.Net.HttpStatusCode status, string? body, string fallback)
        {
            if (status == System.Net.HttpStatusCode.Unauthorized)
                return "نشست شما منقضی شده است. لطفاً از سامانه خارج شده و دوباره وارد شوید.";

            if (status == System.Net.HttpStatusCode.Forbidden)
                return "دسترسی ادمین برای این عملیات تأیید نشد. اگر نقش شما به‌تازگی تغییر کرده، از سامانه خارج شده و دوباره وارد شوید.";

            var detail = body?.Trim();
            if (!string.IsNullOrEmpty(detail) && detail.StartsWith("{"))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(detail);
                    foreach (var key in new[] { "message", "detail", "title" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            detail = value.GetString();
                            break;
                        }
                    }
                }
                catch (System.Text.Json.JsonException) { }
            }

            if (string.IsNullOrWhiteSpace(detail) || detail!.Length > 300)
                return $"{fallback} (کد خطا: {(int)status})";

            return $"{fallback} ({detail})";
        }

        #region Login
        // ذخیره‌ی توکن‌ها و اطلاعات کاربر در نشست؛ برای ورود عادی و ورود یکپارچه (SSO) یکسان است.
        private void SetLoginSession(LoginResponse loginResponse)
        {
            HttpContext.Session.SetString("JwtToken", loginResponse.Tokens!.AccessToken);
            HttpContext.Session.SetString("RefreshToken", loginResponse.Tokens.RefreshToken ?? "");

            HttpContext.Session.SetString("UserRole", loginResponse.Role?.RoleName ?? "");
            HttpContext.Session.SetString("UserRoleId", loginResponse.Role?.RoleId.ToString() ?? "0");
            HttpContext.Session.SetString("UserName", loginResponse.Name ?? "");
            HttpContext.Session.SetString("UserLastName", loginResponse.LastName ?? "");
            HttpContext.Session.SetString("UserId", loginResponse.UserId.ToString());
            HttpContext.Session.SetString("Username", loginResponse.Username ?? "");
        }

        [HttpGet]
        public IActionResult Login()
        {
            return View();
        }
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (!_captchaValidatorService.HasRequestValidCaptchaEntry())
            {
                return Json(new { success = false, message = "کد امنیتی اشتباه است." });
            }

            if (!ModelState.IsValid)
            {
                return Json(new { success = false, message = "لطفاً همه فیلدها را وارد کنید." });
            }

            try
            {
                var response = await _client.PostAsJsonAsync("auth/login", model);

                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode is 412 or 423 or 428 or 409)
                    {
                        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                        return Json(new
                        {
                            success = false,
                            otp = (int)response.StatusCode == 412,
                            renew = (int)response.StatusCode == 428,
                            renewed = (int)response.StatusCode == 409,
                            message = body.GetProperty("message").GetString(),
                            guidance = body.TryGetProperty("guidance", out var guidance) ? (System.Text.Json.JsonElement?)guidance : null
                        });
                    }
                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        return Json(new { success = false, otp = false, renew = false, message = "نام کاربری یا رمز عبور اشتباه است." });
                    }

                    return Json(new { success = false, message = "ارتباط با سرور برقرار نشد. لطفاً بعداً دوباره تلاش کنید." });
                }

                var loginResponse = await response.Content.ReadFromJsonAsync<LoginResponse>();

                if (loginResponse?.Tokens?.AccessToken == null)
                {
                    return Json(new { success = false, message = "توکن دریافت نشد." });
                }

                SetLoginSession(loginResponse);

                return Json(new
                {
                    success = true,
                    redirectUrl = Url.Action(
                        "Dashboard",
                        "Report",
                        new { area = "AccessControlReports" })
                });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }
        #endregion

        /// <summary>
        /// ورود یکپارچه از کارت سامانه در پورتال اینترانت (docs/sso.md در مخزن اینترانت). بلیت را به API می‌دهد؛ API آن را با کلید خودش از اینترانت
        /// تحویل می‌گیرد، کاربر فعال با همان نام کاربری را پیدا می‌کند و توکن می‌دهد. returnUrl پذیرفته نمی‌شود؛ مقصد همیشه داشبورد است.
        /// </summary>
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> Sso(string? ticket)
        {
            if (string.IsNullOrWhiteSpace(ticket) || ticket.Length != 43)
                return SsoFailed("پیوند ورود معتبر نیست؛ دوباره از پورتال اینترانت روی کارت سامانه بزنید.");

            try
            {
                var response = await _client.PostAsJsonAsync("auth/sso", new { ticket });
                if (!response.IsSuccessStatusCode)
                    return SsoFailed(await SsoMessageAsync(response));

                var loginResponse = await response.Content.ReadFromJsonAsync<LoginResponse>();
                if (loginResponse?.Tokens?.AccessToken == null)
                    return SsoFailed("توکن دریافت نشد.");

                // نشست قبلی این مرورگر (شاید کاربر دیگری) کامل پاک می‌شود.
                await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                HttpContext.Session.Clear();
                SetLoginSession(loginResponse);
                return RedirectToAction("Dashboard", "Report", new { area = "AccessControlReports" });
            }
            catch (Exception)
            {
                return SsoFailed("خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید.");
            }
        }

        private IActionResult SsoFailed(string message)
        {
            ViewBag.ErrorMessage = message;
            return View("Login", new LoginViewModel());
        }

        private static async Task<string> SsoMessageAsync(HttpResponseMessage response)
        {
            const string fallback = "ورود یکپارچه انجام نشد. با مدیر سامانه تماس بگیرید.";
            try
            {
                var body = await response.Content.ReadAsStringAsync();
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == System.Text.Json.JsonValueKind.String)
                    return message.GetString() ?? fallback;
            }
            catch (System.Text.Json.JsonException) { }
            return fallback;
        }

        #region Logout
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout()
        {
            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                var refreshToken = HttpContext.Session.GetString("RefreshToken");

                HttpContext.Session.Remove("JwtToken");
                HttpContext.Session.Remove("RefreshToken");
                HttpContext.Session.Clear();

                await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

                if (!string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(refreshToken))
                {
                    _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    var response = await _client.PostAsJsonAsync("auth/refresh/revoke", new { RefreshToken = refreshToken });
                    if (!response.IsSuccessStatusCode)
                    {
                        //Console.WriteLine($"Failed to revoke refresh token: {await response.Content.ReadAsStringAsync()}");
                    }
                }

                TempData["SuccessLogoutMessage"] = "شما با موفقیت از سیستم خارج شدید.";
                return RedirectToAction("Login");
            }
            catch (Exception)
            {
                ViewBag.ErrorMessage = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید.";
                return RedirectToAction("Login");
            }
        }
        #endregion

        #region Users
        [HttpGet]
        public async Task<IActionResult> Users()
        {
            if (!IsAdmin())
            {
                TempData["ErrorMessage"] = "شما دسترسی لازم برای مدیریت کاربران را ندارید.";
                return RedirectToAction("Dashboard", "Report", new { area = "AccessControlReports" });
            }

            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    TempData["ErrorMessage"] = "لطفاً ابتدا وارد سیستم شوید.";
                    return RedirectToAction("Login");
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.GetAsync("Auth/GetUsers");
                if (response.IsSuccessStatusCode)
                {
                    var users = await response.Content.ReadFromJsonAsync<List<UserViewModel>>();
                    ViewData["CanResetUsers"] = true;
                    return View(users ?? new List<UserViewModel>());
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync();
                    TempData["ErrorMessage"] = "خطا در دریافت کاربران.";
                    return View(new List<UserViewModel>());
                }
            }
            catch (Exception)
            {
                TempData["ErrorMessage"] = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید.";
                return View(new List<UserViewModel>());
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateUser(CreateUserViewModel model)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });
            try
            {
                if (!ModelState.IsValid)
                {
                    var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);
                    return Json(new { success = false, message = string.Join(" | ", errors) });
                }

                if (model.Password != model.ConfirmPassword)
                {
                    return Json(new { success = false, message = "رمز عبور و تأیید رمز عبور یکسان نیستند" });
                }

                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید" });
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.PostAsJsonAsync("Auth/register", new
                {
                    model.Name,
                    model.LastName,
                    model.Username,
                    model.Password,
                    model.NationalId,
                    model.MobileNumber,
                    model.RoleId
                });

                if (response.IsSuccessStatusCode)
                {
                    return Json(new { success = true, message = "حساب ایجاد شد. کاربر باید رمز موقت را در اولین ورود تغییر دهد." });
                }
                else
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    return Json(new { success = false, message = ApiFailureMessage(response.StatusCode, errorContent, "خطا در ایجاد کاربر.") });
                }
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> ResetUser(long id)
        {
            if (!IsAdmin())
                return Forbid();
            var token = HttpContext.Session.GetString("JwtToken");
            if (string.IsNullOrEmpty(token))
                return Unauthorized();

            using var request = new HttpRequestMessage(HttpMethod.Post, $"Auth/ResetUser/{id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                return Json(new { success = false, message = ApiFailureMessage(response.StatusCode, body, "بازنشانی حساب انجام نشد.") });

            return Content(body, "application/json");
        }

        [HttpGet]
        public async Task<IActionResult> EditUser(long id)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });
            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید." });
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.GetAsync($"Auth/GetUsers");
                if (response.IsSuccessStatusCode)
                {
                    var users = await response.Content.ReadFromJsonAsync<List<UserViewModel>>();
                    var user = users?.FirstOrDefault(u => u.UserId == id);
                    if (user == null)
                    {
                        return Json(new { success = false, message = "کاربر یافت نشد." });
                    }
                    return Json(new
                    {
                        success = true,
                        userId = user.UserId,
                        name = user.Name,
                        lastName = user.LastName,
                        username = user.Username,
                        nationalId = user.NationalId,
                        mobileNumber = user.MobileNumber,
                        roleId = user.RoleId,
                        isActive = user.IsActive
                    });
                }
                return Json(new { success = false, message = "خطا در دریافت اطلاعات کاربر" });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateUser(UpdateUserViewModel model)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });
            try
            {
                if (!string.IsNullOrEmpty(model.Password) && model.Password != model.ConfirmPassword)
                {
                    return Json(new { success = false, message = "رمز عبور و تأیید رمز عبور یکسان نیستند" });
                }

                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید" });
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                // ساختن آبجکت برای ارسال به API
                var updateData = new
                {
                    model.Name,
                    model.LastName,
                    model.Username,
                    Password = string.IsNullOrEmpty(model.Password) ? null : model.Password,
                    model.NationalId,
                    model.MobileNumber,
                    model.RoleId
                };

                var response = await _client.PostAsJsonAsync($"Auth/UpdateUser/{model.UserId}", updateData);

                if (response.IsSuccessStatusCode)
                {
                    return Json(new { success = true, message = string.IsNullOrEmpty(model.Password) ? "اطلاعات کاربر ذخیره شد." : "رمز موقت ثبت شد. کاربر در ورود بعدی رمز تازه تعیین می‌کند." });
                }
                else
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    return Json(new { success = false, message = ApiFailureMessage(response.StatusCode, errorContent, "خطا در به‌روزرسانی کاربر.") });
                }
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SoftDeleteUser(long id)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });
            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    return Json(new { success = false, message = "توکن یافت نشد. لطفاً دوباره وارد سیستم شوید." });
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.PostAsync($"Auth/SoftDeleteUser/{id}", null);

                if (response.IsSuccessStatusCode)
                {
                    // خواندن پیام از پاسخ API
                    var result = await response.Content.ReadAsStringAsync();
                    return Json(new { success = true, message = result ?? "کاربر با موفقیت غیرفعال شد." });
                }
                else
                {
                    var error = await response.Content.ReadAsStringAsync();
                    return Json(new { success = false, message = ApiFailureMessage(response.StatusCode, error, "خطا در غیرفعال کردن کاربر.") });
                }
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RestoreUser(long id)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });
            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید" });
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.PostAsync($"Auth/RestoreUser/{id}", null);

                if (response.IsSuccessStatusCode)
                {
                    return Json(new { success = true, message = "کاربر با موفقیت فعال شد" });
                }
                else
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    return Json(new { success = false, message = ApiFailureMessage(response.StatusCode, errorContent, "خطا در فعال‌سازی کاربر.") });
                }
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpGet]
        [Authorize]
        public async Task<IActionResult> GetUserProfile()
        {
            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    return Json(new { success = false, message = "توکن یافت نشد." });
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.GetAsync("Auth/GetCurrentUser");

                if (response.IsSuccessStatusCode)
                {
                    var userInfo = await response.Content.ReadFromJsonAsync<UserProfileViewModel>();
                    return Json(new
                    {
                        success = true,
                        name = userInfo.Name,
                        lastName = userInfo.LastName,
                        role = userInfo.Role
                    });
                }

                return Json(new { success = false, message = "خطا در دریافت اطلاعات کاربر" });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetRoles()
        {
            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                    return Unauthorized(); // یا return Json(new List<RoleViewModel>());

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.GetAsync("Auth/GetRoles");

                if (response.IsSuccessStatusCode)
                {
                    var roles = await response.Content.ReadFromJsonAsync<List<RoleViewModel>>();
                    return Ok(roles); // فقط لیست رو برگردون
                }

                return Ok(new List<RoleViewModel>()); // لیست خالی
            }
            catch (Exception)
            {
                return Ok(new List<RoleViewModel>());
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
        {
            if (!ModelState.IsValid)
            {
                return Json(new { success = false, message = "لطفاً همه فیلدها را به درستی پر کنید." });
            }

            if (model.NewPassword != model.ConfirmNewPassword)
            {
                return Json(new { success = false, message = "رمز عبور جدید و تأیید رمز عبور یکسان نیستند." });
            }

            var token = HttpContext.Session.GetString("JwtToken");
            if (string.IsNullOrEmpty(token))
            {
                return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید." });
            }

            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await _client.PostAsJsonAsync("Auth/ChangePassword", model);
            if (response.IsSuccessStatusCode)
            {
                HttpContext.Session.Clear();
                await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                TempData["SuccessLogoutMessage"] = "رمز عبور تغییر کرد. با رمز تازه وارد شوید.";
                return Json(new { success = true, redirectUrl = Url.Action("Login"), message = "رمز عبور تغییر کرد." });
            }

            var error = await response.Content.ReadAsStringAsync();
            return Json(new { success = false, message = ApiFailureMessage(response.StatusCode, error, "خطا در تغییر رمز عبور.") });
        }

        [HttpGet]
        public async Task<IActionResult> EditProfile()
        {
            var userInfo = new UserInfo
            {
                UserId = long.Parse(HttpContext.Session.GetString("UserId") ?? "0"),
                Username = HttpContext.Session.GetString("Username") ?? "",
                Name = HttpContext.Session.GetString("UserName") ?? "",
                LastName = HttpContext.Session.GetString("UserLastName") ?? "",
                Role = HttpContext.Session.GetString("UserRole") ?? "بدون نقش"
            };

            if (userInfo.UserId == 0)
            {
                ViewBag.ErrorMessage = "لطفاً ابتدا وارد سیستم شوید.";
                return RedirectToAction("Login");
            }

            var token = HttpContext.Session.GetString("JwtToken");
            if (!string.IsNullOrEmpty(token))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "Auth/GetCurrentUser");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _client.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    var details = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                    if (details.TryGetProperty("passwordDaysLeft", out var days)) ViewBag.PasswordDaysLeft = days.GetInt32();
                }
            }
            return View(userInfo);
        }

        #endregion

        #region ForgotPassword
        [AllowAnonymous]
        public IActionResult ForgotPassword(ForgotPasswordStartViewModel model)
        {
            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> StartForgotPassword(ForgotPasswordStartViewModel model)
        {
            if (!ModelState.IsValid)
                return Json(new { success = false, message = GetFirstModelError() ?? "اطلاعات وارد شده معتبر نیست." });

            if (!IsValidNationalId(model.NationalId) || !IsValidMobileNumber(model.MobileNumber))
                return Json(new { success = false, message = "کد ملی یا شماره همراه معتبر نیست." });

            try
            {
                var response = await _client.PostAsJsonAsync("Auth/forgot-password/start", new
                {
                    model.NationalId,
                    model.MobileNumber
                });

                var apiResult = await ReadForgotPasswordApiResponse(response);
                if (response.IsSuccessStatusCode)
                {
                    return Json(new
                    {
                        success = true,
                        message = apiResult?.Message ?? "در صورت تطابق اطلاعات، کد تأیید ارسال می‌شود.",
                        expiresInSeconds = apiResult?.ExpiresInSeconds
                    });
                }

                return Json(new { success = false, message = apiResult?.Message ?? "امکان ارسال کد تأیید وجود ندارد." });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyForgotPasswordCode(ForgotPasswordVerifyViewModel model)
        {
            if (!ModelState.IsValid)
                return Json(new { success = false, message = GetFirstModelError() ?? "کد تأیید معتبر نیست." });

            if (!IsValidNationalId(model.NationalId) || !IsValidMobileNumber(model.MobileNumber) || !Regex.IsMatch(model.Code ?? "", "^\\d{5}$"))
                return Json(new { success = false, message = "کد تأیید معتبر نیست." });

            try
            {
                var response = await _client.PostAsJsonAsync("Auth/forgot-password/verify", new
                {
                    model.NationalId,
                    model.MobileNumber,
                    model.Code
                });

                var apiResult = await ReadForgotPasswordApiResponse(response);
                if (response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(apiResult?.ResetToken))
                    return Json(new { success = true, message = apiResult.Message ?? "کد تأیید شد.", resetToken = apiResult.ResetToken });

                return Json(new { success = false, message = apiResult?.Message ?? "کد تأیید نامعتبر یا منقضی شده است." });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetForgotPassword(ForgotPasswordResetViewModel model)
        {
            if (!ModelState.IsValid)
                return Json(new { success = false, message = GetFirstModelError() ?? "اطلاعات بازنشانی رمز عبور معتبر نیست." });

            if (string.IsNullOrWhiteSpace(model.ResetToken) ||
                string.IsNullOrWhiteSpace(model.NewPassword) ||
                model.NewPassword != model.ConfirmNewPassword)
            {
                return Json(new { success = false, message = "رمز جدید و تکرار آن را بررسی کنید." });
            }

            try
            {
                var response = await _client.PostAsJsonAsync("Auth/forgot-password/reset", new
                {
                    model.ResetToken,
                    model.NewPassword,
                    model.ConfirmNewPassword
                });

                var apiResult = await ReadForgotPasswordApiResponse(response);
                if (response.IsSuccessStatusCode)
                    return Json(new { success = true, message = apiResult?.Message ?? "رمز عبور با موفقیت تغییر کرد.", redirectUrl = Url.Action("Login", "Account", new { area = "Security" }) });

                return Json(new { success = false, message = apiResult?.Message ?? "نشست بازنشانی نامعتبر یا منقضی شده است." });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        private static async Task<ForgotPasswordApiResponse?> ReadForgotPasswordApiResponse(HttpResponseMessage response)
        {
            try
            {
                return await response.Content.ReadFromJsonAsync<ForgotPasswordApiResponse>();
            }
            catch (Exception)
            {
                return new ForgotPasswordApiResponse
                {
                    Message = await response.Content.ReadAsStringAsync()
                };
            }
        }

        private string? GetFirstModelError()
        {
            return ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => e.ErrorMessage)
                .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message));
        }

        #endregion

        private static bool IsValidNationalId(string? nationalId)
            => !string.IsNullOrWhiteSpace(nationalId) && Regex.IsMatch(nationalId, "^\\d{10}$");

        private static bool IsValidMobileNumber(string? mobileNumber)
            => !string.IsNullOrWhiteSpace(mobileNumber) && Regex.IsMatch(mobileNumber, "^09\\d{9}$");


        #region ServiceLogs
        [HttpGet]
        public async Task<IActionResult> ServiceLogs(string? service, string? stage, int page = 1, int pageSize = 50)
        {
            if (!IsAdmin())
            {
                TempData["ErrorMessage"] = "شما دسترسی لازم برای مشاهده‌ی لاگ سرویس‌ها را ندارید.";
                return RedirectToAction("Dashboard", "Report", new { area = "AccessControlReports" });
            }

            var model = new ServiceLogsPageViewModel { Service = service, Stage = stage, PageSize = pageSize, Page = page };

            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    TempData["ErrorMessage"] = "لطفاً ابتدا وارد سیستم شوید.";
                    return RedirectToAction("Login");
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                var query = new List<string> { $"page={page}", $"pageSize={pageSize}" };
                if (!string.IsNullOrWhiteSpace(service)) query.Add($"service={Uri.EscapeDataString(service)}");
                if (!string.IsNullOrWhiteSpace(stage)) query.Add($"stage={Uri.EscapeDataString(stage)}");

                var response = await _client.GetAsync("ServiceLogs?" + string.Join("&", query));
                if (response.IsSuccessStatusCode)
                {
                    var data = await response.Content.ReadFromJsonAsync<ServiceLogsPageViewModel>();
                    if (data != null)
                    {
                        model.Summary = data.Summary;
                        model.Items = data.Items;
                        model.Page = data.Page;
                        model.PageSize = data.PageSize;
                        model.TotalCount = data.TotalCount;
                        model.TotalPages = data.TotalPages;
                        model.TodayCount = data.TodayCount;
                        model.DailyLimit = data.DailyLimit;
                    }
                }
                else
                {
                    ViewBag.ErrorMessage = ApiFailureMessage(response.StatusCode, await response.Content.ReadAsStringAsync(), "خطا در دریافت لاگ سرویس‌ها.");
                }
            }
            catch (Exception)
            {
                ViewBag.ErrorMessage = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید.";
            }

            return View(model);
        }
        #endregion

        #region Roles
        [HttpGet]
        public async Task<IActionResult> Roles()
        {
            if (!IsAdmin())
            {
                TempData["ErrorMessage"] = "شما دسترسی لازم برای مدیریت نقش‌ها را ندارید.";
                return RedirectToAction("Dashboard", "Report", new { area = "AccessControlReports" });
            }

            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                {
                    TempData["ErrorMessage"] = "لطفاً ابتدا وارد سیستم شوید.";
                    return RedirectToAction("Login");
                }

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.GetAsync("Roles");
                if (response.IsSuccessStatusCode)
                {
                    var roles = await response.Content.ReadFromJsonAsync<List<RoleItemViewModel>>();
                    return View(roles ?? new List<RoleItemViewModel>());
                }

                ViewBag.ErrorMessage = "خطا در دریافت نقش‌ها.";
                return View(new List<RoleItemViewModel>());
            }
            catch (Exception)
            {
                ViewBag.ErrorMessage = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید.";
                return View(new List<RoleItemViewModel>());
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<IActionResult> CreateRole([FromBody] RoleFormViewModel model) => SaveRole(model, isNew: true);

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<IActionResult> UpdateRole([FromBody] RoleFormViewModel model) => SaveRole(model, isNew: false);

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteRole(int id)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });

            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                    return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید." });

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var response = await _client.PostAsync($"Roles/{id}/delete", null);

                if (response.IsSuccessStatusCode)
                    return Json(new { success = true });

                var error = await response.Content.ReadFromJsonAsync<RoleApiError>();
                return Json(new { success = false, message = error?.Message ?? "خطا در حذف نقش." });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        private async Task<IActionResult> SaveRole(RoleFormViewModel model, bool isNew)
        {
            if (!IsAdmin())
                return Json(new { success = false, message = "شما دسترسی لازم برای این عملیات را ندارید." });

            if (!ModelState.IsValid)
            {
                var errors = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage);
                return Json(new { success = false, message = string.Join(" | ", errors) });
            }

            try
            {
                var token = HttpContext.Session.GetString("JwtToken");
                if (string.IsNullOrEmpty(token))
                    return Json(new { success = false, message = "لطفاً ابتدا وارد سیستم شوید." });

                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var payload = new { model.RoleName, model.IsActive };
                var response = isNew
                    ? await _client.PostAsJsonAsync("Roles", payload)
                    : await _client.PostAsJsonAsync($"Roles/{model.RoleId}/update", payload);

                if (response.IsSuccessStatusCode)
                    return Json(new { success = true });

                var error = await response.Content.ReadFromJsonAsync<RoleApiError>();
                return Json(new { success = false, message = error?.Message ?? "خطا در ذخیره نقش." });
            }
            catch (Exception)
            {
                return Json(new { success = false, message = "خطای غیرمنتظره‌ای رخ داد. لطفاً بعداً دوباره تلاش کنید." });
            }
        }

        private class RoleApiError
        {
            [System.Text.Json.Serialization.JsonPropertyName("message")]
            public string? Message { get; set; }
        }
        #endregion
    }
}
