using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PadelBooking.Data;
using PadelBooking.Models;
using Microsoft.AspNetCore.Authorization;
namespace PadelBooking.Controllers;

public class AccountController : Controller
{
    private readonly AppDbContext _db;

    public AccountController(AppDbContext db) => _db = db;

    [HttpGet]
    public IActionResult Register() => View();

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Register(RegisterViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        if (await _db.Users.AnyAsync(u => u.Phone == model.Phone))
        {
            ModelState.AddModelError(nameof(model.Phone), "رقم التليفون مسجل بالفعل.");
            return View(model);
        }

        var user = new User
        {
            Name = model.Name.Trim(),
            Phone = model.Phone,
            PasswordHash = PasswordHasher.Hash(model.Password)
        };

        _db.Users.Add(user);
        await _db.SaveChangesAsync();

        await SignIn(user);

        return RedirectToAction("Index", "Booking");
    }

    [HttpGet]
    public IActionResult Login() => View();

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Phone == model.Phone);

        if (user == null || !PasswordHasher.Verify(model.Password, user.PasswordHash))
        {
            ModelState.AddModelError("", "رقم التليفون أو كلمة المرور غير صحيحة.");
            return View(model);
        }

        await SignIn(user);

        if (user.Role == "Admin")
            return RedirectToAction("Index", "Admin");

        if (user.Role == "CourtManager")
            return RedirectToAction("Index", "Manager");

        return RedirectToAction("Index", "Booking");
    }

    private async Task SignIn(User user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Name),
            new(ClaimTypes.MobilePhone, user.Phone),
            new(ClaimTypes.Role, user.Role)
        };

        var identity = new ClaimsIdentity(
            claims,
            CookieAuthenticationDefaults.AuthenticationScheme
        );

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity)
        );
    }

    [HttpGet]
    public IActionResult ForgotPassword() => View();

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(string phone)
    {
        phone = (phone ?? "").Trim();

        if (string.IsNullOrWhiteSpace(phone) || phone.Length < 10 || phone.Length > 20)
        {
            ModelState.AddModelError(nameof(phone), "اكتب رقم الموبايل المسجل بشكل صحيح.");
            return View();
        }

        // طلبات استعادة كلمة المرور متاحة للعملاء فقط.
        // حسابات الأدمن ومسؤولي الملعب يديرها الأدمن.
        var exists = await _db.Users.AnyAsync(u =>
            u.Phone == phone && u.Role == "User"
        );

        if (exists)
        {
            var recent = await _db.PasswordResetRequests.AnyAsync(r =>
                r.Phone == phone &&
                !r.IsResolved &&
                r.CreatedAt > DateTime.Now.AddHours(-24)
            );

            if (!recent)
            {
                _db.PasswordResetRequests.Add(
                    new PasswordResetRequest { Phone = phone }
                );

                await _db.SaveChangesAsync();
            }
        }

        TempData["Message"] =
            "لو الرقم مسجل كعميل، تم إرسال طلبك للإدارة. تواصل مع الملعب للتحقق من هويتك واستعادة الحساب.";

        return RedirectToAction(nameof(ForgotPassword));
    }
[Authorize]
    [HttpGet]
    public IActionResult ChangePassword() => View();
[Authorize]
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        var idClaim = User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (!int.TryParse(idClaim, out var userId))
            return Challenge();

        var user = await _db.Users.FindAsync(userId);

        if (user == null)
            return Challenge();

        if (!PasswordHasher.Verify(model.CurrentPassword, user.PasswordHash))
        {
            ModelState.AddModelError(
                nameof(model.CurrentPassword),
                "كلمة المرور الحالية غير صحيحة."
            );

            return View(model);
        }

        if (PasswordHasher.Verify(model.NewPassword, user.PasswordHash))
        {
            ModelState.AddModelError(
                nameof(model.NewPassword),
                "اختار كلمة مرور مختلفة عن الحالية."
            );

            return View(model);
        }

        user.PasswordHash = PasswordHasher.Hash(model.NewPassword);

        await _db.SaveChangesAsync();

        TempData["Message"] = "تم تغيير كلمة المرور بنجاح.";

        return RedirectToAction("ChangePassword");
    }
[Authorize]
[HttpPost, ValidateAntiForgeryToken]
public async Task<IActionResult> Logout()
{
    await HttpContext.SignOutAsync(
        CookieAuthenticationDefaults.AuthenticationScheme
    );

    return RedirectToAction("Index", "Home");
}
}
