
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PadelBooking.Data;
using PadelBooking.Models;

namespace PadelBooking.Controllers;

[Authorize(Roles = "Admin")]
public class AdminController : Controller
{
    private readonly AppDbContext _db;

    public AdminController(AppDbContext db) => _db = db;

    private async Task<CourtSettings> Settings()
    {
        return await _db.CourtSettings.FirstOrDefaultAsync()
               ?? new CourtSettings();
    }

    // لوحة الإدارة
    public async Task<IActionResult> Index(string? date)
    {
        var chosen = DateTime.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed) ? parsed.Date : DateTime.Today;

        var settings = await Settings();
        var now = DateTime.Now;

        // انتهاء الحجوزات القديمة فقط التي لها وقت انتهاء
        var expired = await _db.Bookings
            .Where(b =>
                b.Status == "Pending" &&
                b.ExpiresAt != null &&
                b.ExpiresAt <= now)
            .ToListAsync();

        foreach (var item in expired)
            item.Status = "Expired";

        if (expired.Count > 0)
            await _db.SaveChangesAsync();

        // عرض حجوزات اليوم بالكامل
        var dayStart = chosen;
        var dayEnd = chosen.AddDays(1);

        var bookings = await _db.Bookings
            .Include(b => b.User)
            .Where(b =>
                b.StartDateTime < dayEnd &&
                b.EndDateTime > dayStart)
            .OrderBy(b => b.StartDateTime)
            .ToListAsync();

        var blocks = await _db.BlockedSlots
            .Where(x =>
                x.StartDateTime < dayEnd &&
                x.EndDateTime > dayStart)
            .OrderBy(x => x.StartDateTime)
            .ToListAsync();

        ViewBag.Date = chosen.ToString("yyyy-MM-dd");

        // يشمل الحجوزات الجديدة Pending بدون انتهاء
        // والحجوزات القديمة Pending التي لم تنته مهلتها
        ViewBag.PendingCount = await _db.Bookings
            .CountAsync(b =>
                b.Status == "Pending" &&
                (b.ExpiresAt == null || b.ExpiresAt > now));

        ViewBag.TodayCount = await _db.Bookings
            .CountAsync(b =>
                b.StartDateTime >= DateTime.Today &&
                b.StartDateTime < DateTime.Today.AddDays(1) &&
                b.Status != "Cancelled" &&
                b.Status != "Rejected" &&
                b.Status != "Expired" &&
                (b.Status != "Pending" ||
                 b.ExpiresAt == null ||
                 b.ExpiresAt > now));

        ViewBag.Blocks = blocks;
        ViewBag.Settings = settings;

        return View(bookings);
    }

    // إعدادات الجدول
    public async Task<IActionResult> Schedule()
    {
        ViewBag.Settings = await Settings();
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveSchedule(
        int openHour,
        int closeHour,
        int slotMinutes,
        decimal pricePerHour,
        string contactPhone,
        string[] workingDays)
    {
        if (openHour != 11 ||
            closeHour != 28 ||
            slotMinutes < 30 ||
            slotMinutes > 240 ||
            (60 * 4) % slotMinutes != 0 ||
            (60 * 13) % slotMinutes != 0 ||
            pricePerHour < 0)
        {
            TempData["Message"] =
                "مواعيد العمل ثابتة من 11 صباحًا إلى 4 صباحًا، وراجع مدة الحجز والسعر.";

            return RedirectToAction(nameof(Schedule));
        }

        var s = await Settings();

        s.OpenHour = 11;
        s.CloseHour = 28;
        s.SlotMinutes = slotMinutes;
        s.PricePerHour = pricePerHour;
        s.ContactPhone = contactPhone?.Trim() ?? "";

        s.WorkingDays = string.Join(",",
            (workingDays ?? Array.Empty<string>())
            .Where(x => int.TryParse(x, out var d) && d >= 0 && d <= 6)
            .Distinct());

        await _db.SaveChangesAsync();

        TempData["Message"] = "تم حفظ إعدادات مواعيد الملعب.";

        return RedirectToAction(nameof(Schedule));
    }

    // إغلاق يوم كامل
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> BlockDay(DateTime date, string? reason)
    {
        var start = date.Date;
        var end = start.AddDays(1);
        var now = DateTime.Now;

        if (start < now ||
            await _db.Bookings.AnyAsync(b =>
                b.StartDateTime < end &&
                b.EndDateTime > start &&
                b.Status != "Rejected" &&
                b.Status != "Cancelled" &&
                b.Status != "Expired" &&
                (b.Status != "Pending" ||
                 b.ExpiresAt == null ||
                 b.ExpiresAt > now)))
        {
            TempData["Message"] =
                "لا يمكن إغلاق يوم بدأ بالفعل أو يحتوي على حجوزات نشطة.";

            return RedirectToAction(
                nameof(Index),
                new { date = date.ToString("yyyy-MM-dd") });
        }

        var existing = await _db.BlockedSlots.AnyAsync(x =>
            x.StartDateTime == start &&
            x.EndDateTime == end);

        if (!existing)
        {
            _db.BlockedSlots.Add(new BlockedSlot
            {
                StartDateTime = start,
                EndDateTime = end,
                Reason = string.IsNullOrWhiteSpace(reason)
                    ? "إغلاق يوم كامل"
                    : reason.Trim()
            });
        }

        await _db.SaveChangesAsync();

        TempData["Message"] = "تم إغلاق اليوم.";

        return RedirectToAction(
            nameof(Index),
            new { date = date.ToString("yyyy-MM-dd") });
    }

    // إغلاق موعد محدد
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> BlockSlot(
        DateTime startDateTime,
        string? reason)
    {
        var s = await Settings();

        if (s.SlotMinutes <= 0)
            return BadRequest("إعدادات مدة الحجز غير صحيحة.");

        var end = startDateTime.AddMinutes(s.SlotMinutes);
        var now = DateTime.Now;

        if (startDateTime < now ||
            await _db.Bookings.AnyAsync(b =>
                b.StartDateTime < end &&
                b.EndDateTime > startDateTime &&
                b.Status != "Rejected" &&
                b.Status != "Cancelled" &&
                b.Status != "Expired" &&
                (b.Status != "Pending" ||
                 b.ExpiresAt == null ||
                 b.ExpiresAt > now)))
        {
            TempData["Message"] = "لا يمكن إغلاق موعد ماضٍ أو محجوز.";

            return RedirectToAction(
                nameof(Index),
                new { date = startDateTime.Date.ToString("yyyy-MM-dd") });
        }

        if (!await _db.BlockedSlots.AnyAsync(x =>
                x.StartDateTime < end &&
                x.EndDateTime > startDateTime))
        {
            _db.BlockedSlots.Add(new BlockedSlot
            {
                StartDateTime = startDateTime,
                EndDateTime = end,
                Reason = string.IsNullOrWhiteSpace(reason)
                    ? "مغلق بواسطة الإدارة"
                    : reason.Trim()
            });
        }

        await _db.SaveChangesAsync();

        TempData["Message"] = "تم إغلاق الموعد.";

        return RedirectToAction(
            nameof(Index),
            new { date = startDateTime.Date.ToString("yyyy-MM-dd") });
    }

    // إعادة فتح موعد مغلق
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Unblock(int id)
    {
        var x = await _db.BlockedSlots.FindAsync(id);

        if (x != null)
        {
            var d = x.StartDateTime.Date;

            _db.BlockedSlots.Remove(x);
            await _db.SaveChangesAsync();

            return RedirectToAction(
                nameof(Index),
                new { date = d.ToString("yyyy-MM-dd") });
        }

        return RedirectToAction(nameof(Index));
    }

    // صفحة الحجز اليدوي
    public async Task<IActionResult> ManualBooking(string? date)
    {
        var d = DateTime.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed) ? parsed.Date : DateTime.Today;

        if (d < DateTime.Today)
            d = DateTime.Today;

        var s = await Settings();
        var slots = new List<DateTime>();

       bool isWorkingDay = (s.WorkingDays ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Contains(((int)d.DayOfWeek).ToString());

        if (isWorkingDay && s.SlotMinutes > 0)
        {
            // من منتصف الليل حتى 4 صباحاً
            var earlyEnd = d.AddHours(4);

            for (var x = d;
                 x.AddMinutes(s.SlotMinutes) <= earlyEnd;
                 x = x.AddMinutes(s.SlotMinutes))
            {
                slots.Add(x);
            }

            // من 11 صباحاً حتى منتصف الليل
            var workStart = d.AddHours(11);
            var dayEnd = d.AddDays(1);

            for (var x = workStart;
                 x.AddMinutes(s.SlotMinutes) <= dayEnd;
                 x = x.AddMinutes(s.SlotMinutes))
            {
                slots.Add(x);
            }
        }

        var dayStart = d;
        var dayEndDate = d.AddDays(1);
        var now = DateTime.Now;

        var booked = await _db.Bookings
            .Where(b =>
                b.StartDateTime < dayEndDate &&
                b.EndDateTime > dayStart &&
                b.Status != "Rejected" &&
                b.Status != "Cancelled" &&
                b.Status != "Expired" &&
                (b.Status != "Pending" ||
                 b.ExpiresAt == null ||
                 b.ExpiresAt > now))
            .Select(b => new
            {
                b.StartDateTime,
                b.EndDateTime
            })
            .ToListAsync();

        var blocked = await _db.BlockedSlots
            .Where(b =>
                b.StartDateTime < dayEndDate &&
                b.EndDateTime > dayStart)
            .Select(b => new
            {
                b.StartDateTime,
                b.EndDateTime
            })
            .ToListAsync();

        slots = slots
            .Where(slot =>
                slot >= now &&
                !booked.Any(b =>
                    b.StartDateTime < slot.AddMinutes(s.SlotMinutes) &&
                    b.EndDateTime > slot) &&
                !blocked.Any(b =>
                    b.StartDateTime < slot.AddMinutes(s.SlotMinutes) &&
                    b.EndDateTime > slot))
            .ToList();

        ViewBag.Date = d.ToString("yyyy-MM-dd");

        ViewBag.Users = await _db.Users
            .Where(u => u.Role == "User")
            .OrderBy(u => u.Name)
            .ToListAsync();

        return View(slots);
    }

    // إنشاء حجز يدوي
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateManual(
        int userId,
        DateTime startDateTime)
    {
        var s = await Settings();

        if (s.SlotMinutes <= 0)
            return BadRequest("إعدادات مدة الحجز غير صحيحة.");

        var now = DateTime.Now;

        var selectedDate = startDateTime.Date;
        var end = startDateTime.AddMinutes(s.SlotMinutes);

        bool isWorkingDay = s.WorkingDays.Split(',')
            .Contains(((int)selectedDate.DayOfWeek).ToString());

        var earlyStart = selectedDate;
        var earlyEnd = selectedDate.AddHours(4);

        var workStart = selectedDate.AddHours(11);
        var workEnd = selectedDate.AddDays(1);

        bool validEarly =
            startDateTime >= earlyStart &&
            end <= earlyEnd &&
            (startDateTime - earlyStart).TotalMinutes % s.SlotMinutes == 0;

        bool validDay =
            startDateTime >= workStart &&
            end <= workEnd &&
            (startDateTime - workStart).TotalMinutes % s.SlotMinutes == 0;

        bool conflict =
            await _db.Bookings.AnyAsync(b =>
                b.StartDateTime < end &&
                b.EndDateTime > startDateTime &&
                b.Status != "Rejected" &&
                b.Status != "Cancelled" &&
                b.Status != "Expired" &&
                (b.Status != "Pending" ||
                 b.ExpiresAt == null ||
                 b.ExpiresAt > now))
            ||
            await _db.BlockedSlots.AnyAsync(x =>
                x.StartDateTime < end &&
                x.EndDateTime > startDateTime);

        if (!await _db.Users.AnyAsync(u =>
                u.Id == userId && u.Role == "User") ||
            startDateTime < now ||
            !isWorkingDay ||
            (!validEarly && !validDay) ||
            conflict)
        {
            TempData["Message"] =
                "العميل أو الموعد غير صالح أو غير متاح.";

            return RedirectToAction(
                nameof(ManualBooking),
                new { date = selectedDate.ToString("yyyy-MM-dd") });
        }

        var manual = new Booking
        {
            UserId = userId,
            StartDateTime = startDateTime,
            EndDateTime = end,
            Status = "Confirmed",
            BookingNumber = "TMP-" + Guid.NewGuid().ToString("N"),
            PaymentStatus = "Paid",
            PaidAmount = (decimal)(end - startDateTime).TotalHours
                         * s.PricePerHour,
            AdminNotes = "حجز يدوي بواسطة الإدارة",
            AdminActionBy = User.Identity?.Name,
            AdminActionAt = now
        };

        _db.Bookings.Add(manual);

        await _db.SaveChangesAsync();

        manual.BookingNumber =
            $"PP-{manual.CreatedAt.Year}-{manual.Id:00000}";

        await _db.SaveChangesAsync();

        TempData["Message"] = "تم تسجيل الحجز اليدوي وتأكيده.";

        return RedirectToAction(
            nameof(Index),
            new { date = selectedDate.ToString("yyyy-MM-dd") });
    }
    // سجل الحجوزات
    public async Task<IActionResult> History(
        string? q,
        string? from,
        string? to,
        string? status)
    {
        var query = _db.Bookings
            .Include(b => b.User)
            .AsQueryable();

        // البحث باسم العميل أو رقم الهاتف
        if (!string.IsNullOrWhiteSpace(q))
        {
            var search = q.Trim();

            query = query.Where(b =>
                b.User != null &&
                (
                    (b.User.Name ?? "").Contains(search) ||
                    (b.User.Phone ?? "").Contains(search)
                ));
        }

        // تاريخ البداية
        if (DateTime.TryParseExact(
            from,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var fromDate))
        {
            query = query.Where(b =>
                b.StartDateTime >= fromDate.Date);
        }

        // تاريخ النهاية شاملًا اليوم المحدد
        if (DateTime.TryParseExact(
            to,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var toDate))
        {
            var endDate = toDate.Date.AddDays(1);

            query = query.Where(b =>
                b.StartDateTime < endDate);
        }

        // فلترة جميع الحالات بما فيها الحجوزات المنتهية
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(b =>
                b.Status == status);
        }

        ViewBag.Q = q;
        ViewBag.From = from;
        ViewBag.To = to;
        ViewBag.Status = status;

        var bookings = await query
            .OrderByDescending(b => b.StartDateTime)
            .ThenByDescending(b => b.Id)
            .Take(500)
            .ToListAsync();

        return View(bookings);
    }

    // التقارير الشهرية
    public async Task<IActionResult> Reports(string? month)
    {
        var m = DateTime.TryParseExact(
            month,
            "yyyy-MM",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            ? new DateTime(parsed.Year, parsed.Month, 1)
            : new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);

        var end = m.AddMonths(1);

        var items = await _db.Bookings
            .Where(b => b.StartDateTime >= m &&
                        b.StartDateTime < end)
            .ToListAsync();

        ViewBag.Month = m.ToString("yyyy-MM");
        ViewBag.Total = items.Count;
        ViewBag.Confirmed = items.Count(x => x.Status == "Confirmed");
        ViewBag.Pending = items.Count(x => x.Status == "Pending");

        ViewBag.Cancelled = items.Count(x =>
            x.Status == "Cancelled" ||
            x.Status == "Rejected");

        var settings = await Settings();

        ViewBag.Revenue = items
            .Where(x => x.Status == "Confirmed")
            .Sum(x => x.PaidAmount);

        return View(items
            .OrderBy(x => x.StartDateTime)
            .ToList());
    }

    // التقرير اليومي
    public async Task<IActionResult> DailyReport(string? date)
    {
        var day = DateTime.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed) ? parsed.Date : DateTime.Today;

        var start = day;
        var end = day.AddDays(1);

        var bookings = await _db.Bookings
            .Include(b => b.User)
            .Where(b =>
                b.StartDateTime < end &&
                b.EndDateTime > start)
            .OrderBy(b => b.StartDateTime)
            .ToListAsync();

        ViewBag.ReportDate = day.ToString("yyyy-MM-dd");

        ViewBag.PaidTotal = bookings
            .Where(b => b.PaymentStatus == "Paid")
            .Sum(b => b.PaidAmount);

        return View(bookings);
    }

    // طلبات إعادة تعيين كلمة المرور
    public async Task<IActionResult> ResetRequests()
    {
        var requests = await _db.PasswordResetRequests
            .Where(r => !r.IsResolved)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync();

        return View(requests);
    }

    [HttpGet]
    public async Task<IActionResult> ResetCustomerPassword(int id)
    {
        var request = await _db.PasswordResetRequests.FindAsync(id);

        if (request == null || request.IsResolved)
            return NotFound();

        var customer = await _db.Users.FirstOrDefaultAsync(u =>
            u.Phone == request.Phone &&
            u.Role == "User");

        if (customer == null)
            return NotFound();

        return View(new AdminResetPasswordViewModel
        {
            RequestId = request.Id,
            UserId = customer.Id,
            CustomerName = customer.Name,
            Phone = customer.Phone
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetCustomerPassword(
        AdminResetPasswordViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        var request = await _db.PasswordResetRequests
            .FindAsync(model.RequestId);

        var customer = await _db.Users.FirstOrDefaultAsync(u =>
            u.Id == model.UserId &&
            u.Role == "User");

        if (request == null ||
            request.IsResolved ||
            customer == null ||
            customer.Phone != request.Phone)
        {
            return NotFound();
        }

        customer.PasswordHash =
            PasswordHasher.Hash(model.NewPassword);

        request.IsResolved = true;

        await _db.SaveChangesAsync();

        TempData["Message"] =
            "تم تعيين كلمة مرور جديدة. سلّمها للعميل بعد التحقق من هويته، واطلب منه تغييرها بعد الدخول.";

        return RedirectToAction(nameof(ResetRequests));
    }

    // تأكيد أو رفض أو إلغاء الحجز
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStatus(
        int id,
        string status,
        string? notes)
    {
        if (status is not ("Confirmed" or "Rejected" or "Cancelled"))
            return BadRequest();

        var booking = await _db.Bookings.FindAsync(id);

        if (booking == null)
            return NotFound();

        var now = DateTime.Now;

        // لا نسمح بإعادة تأكيد حجز قديم انتهت مهلته
        if (status == "Confirmed" && booking.Status == "Expired")
        {
            TempData["Message"] =
                "هذا الحجز انتهت مهلته سابقًا ولا يمكن إعادة تأكيده.";

            return RedirectToAction(
                nameof(Index),
                new { date = booking.StartDateTime.Date.ToString("yyyy-MM-dd") });
        }

        // لا نسمح بتأكيد حجز مرفوض أو ملغي
        if (status == "Confirmed" &&
            booking.Status is "Rejected" or "Cancelled")
        {
            TempData["Message"] =
                "لا يمكن تأكيد حجز مرفوض أو ملغي.";

            return RedirectToAction(
                nameof(Index),
                new { date = booking.StartDateTime.Date.ToString("yyyy-MM-dd") });
        }

        if (status == "Confirmed")
        {
            // إعادة فحص التعارض قبل التأكيد
            var conflict = await _db.Bookings.AnyAsync(b =>
                b.Id != id &&
                b.StartDateTime < booking.EndDateTime &&
                b.EndDateTime > booking.StartDateTime &&
                b.Status != "Rejected" &&
                b.Status != "Cancelled" &&
                b.Status != "Expired" &&
                (b.Status != "Pending" ||
                 b.ExpiresAt == null ||
                 b.ExpiresAt > now));

            if (conflict)
            {
                TempData["Message"] =
                    "الموعد أصبح محجوزاً بحجز آخر؛ لا يمكن تأكيد هذا الطلب.";

                return RedirectToAction(
                    nameof(Index),
                    new { date = booking.StartDateTime.Date.ToString("yyyy-MM-dd") });
            }
        }

        booking.Status = status;
        booking.AdminNotes = notes;
        booking.AdminActionBy = User.Identity?.Name;
        booking.AdminActionAt = now;
        booking.AdminActionReason = notes;

        if (status == "Confirmed")
        {
            booking.PaymentStatus = "Paid";

            if (booking.PaidAmount <= 0)
            {
                var settings = await Settings();

                booking.PaidAmount =
                    (decimal)(booking.EndDateTime - booking.StartDateTime)
                    .TotalHours * settings.PricePerHour;
            }
        }

        await _db.SaveChangesAsync();

        TempData["Message"] = status switch
        {
            "Confirmed" => "تم تأكيد الحجز بنجاح.",
            "Rejected" => "تم رفض الطلب وأصبح الموعد متاحًا للحجز.",
            "Cancelled" => "تم إلغاء الحجز وأصبح الموعد متاحًا للحجز.",
            _ => "تم تحديث حالة الحجز."
        };

        return RedirectToAction(
            nameof(Index),
            new { date = booking.StartDateTime.Date.ToString("yyyy-MM-dd") });
    }
    // عرض وإدارة حسابات مسؤولي الملعب
    public async Task<IActionResult> Managers()
    {
        var managers = await _db.Users
            .Where(u => u.Role == "CourtManager")
            .OrderBy(u => u.Name)
            .ToListAsync();

        return View(managers);
    }

    // إنشاء حساب مسؤول ملعب
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateManager(
        string name,
        string phone,
        string password)
    {
        name = (name ?? "").Trim();
        phone = (phone ?? "").Trim();
        password ??= "";

        if (string.IsNullOrWhiteSpace(name) ||
            name.Length > 100)
        {
            TempData["Message"] = "اكتب اسمًا صحيحًا لمسؤول الملعب.";
            return RedirectToAction(nameof(Managers));
        }

        if (phone.Length < 10 || phone.Length > 20)
        {
            TempData["Message"] = "رقم الهاتف غير صحيح.";
            return RedirectToAction(nameof(Managers));
        }

        if (password.Length < 8)
        {
            TempData["Message"] = "كلمة المرور يجب ألا تقل عن 8 أحرف.";
            return RedirectToAction(nameof(Managers));
        }

        bool phoneExists = await _db.Users
            .AnyAsync(u => u.Phone == phone);

        if (phoneExists)
        {
            TempData["Message"] = "رقم الهاتف مسجل بالفعل بحساب آخر.";
            return RedirectToAction(nameof(Managers));
        }

        var manager = new User
        {
            Name = name,
            Phone = phone,
            PasswordHash = PasswordHasher.Hash(password),
            Role = "CourtManager"
        };

        _db.Users.Add(manager);
        await _db.SaveChangesAsync();

        TempData["Message"] = "تم إنشاء حساب مسؤول الملعب بنجاح.";

        return RedirectToAction(nameof(Managers));
    }

}
