
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PadelBooking.Data;
using PadelBooking.Models;

namespace PadelBooking.Controllers;

[Authorize(Roles = "CourtManager")]
public class ManagerController : Controller
{
    private readonly AppDbContext _db;

    public ManagerController(AppDbContext db)
    {
        _db = db;
    }

    private async Task<CourtSettings> GetSettings()
    {
        return await _db.CourtSettings.FirstOrDefaultAsync()
               ?? new CourtSettings();
    }

    // عرض جدول الحجوزات
    public async Task<IActionResult> Index(string? date)
    {
        var chosen = DateTime.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            ? parsed.Date
            : DateTime.Today;

        var dayEnd = chosen.AddDays(1);

        var bookings = await _db.Bookings
            .Include(b => b.User)
            .Where(b =>
                b.StartDateTime < dayEnd &&
                b.EndDateTime > chosen)
            .OrderBy(b => b.StartDateTime)
            .ToListAsync();

        var blocks = await _db.BlockedSlots
            .Where(x =>
                x.StartDateTime < dayEnd &&
                x.EndDateTime > chosen)
            .OrderBy(x => x.StartDateTime)
            .ToListAsync();

        ViewBag.Date = chosen.ToString("yyyy-MM-dd");
        ViewBag.Blocks = blocks;
        ViewBag.Settings = await GetSettings();

        return View(bookings);
    }

    // صفحة الحجز اليدوي
    public async Task<IActionResult> ManualBooking(string? date)
    {
        var d = DateTime.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
            ? parsed.Date
            : DateTime.Today;

        if (d < DateTime.Today)
            d = DateTime.Today;

        var settings = await GetSettings();
        var slots = new List<DateTime>();

        bool isWorkingDay = (settings.WorkingDays ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Contains(((int)d.DayOfWeek).ToString());

        if (isWorkingDay && settings.SlotMinutes > 0)
        {
            var earlyEnd = d.AddHours(4);

            for (var x = d;
                 x.AddMinutes(settings.SlotMinutes) <= earlyEnd;
                 x = x.AddMinutes(settings.SlotMinutes))
            {
                slots.Add(x);
            }

            var workStart = d.AddHours(11);
            var dayEnd = d.AddDays(1);

            for (var x = workStart;
                 x.AddMinutes(settings.SlotMinutes) <= dayEnd;
                 x = x.AddMinutes(settings.SlotMinutes))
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
                    b.StartDateTime < slot.AddMinutes(settings.SlotMinutes) &&
                    b.EndDateTime > slot) &&
                !blocked.Any(b =>
                    b.StartDateTime < slot.AddMinutes(settings.SlotMinutes) &&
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
        var settings = await GetSettings();

        if (settings.SlotMinutes <= 0)
            return BadRequest("إعدادات مدة الحجز غير صحيحة.");

        var now = DateTime.Now;
        var selectedDate = startDateTime.Date;
        var end = startDateTime.AddMinutes(settings.SlotMinutes);

       bool isWorkingDay = (settings.WorkingDays ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Contains(((int)selectedDate.DayOfWeek).ToString());

        var earlyStart = selectedDate;
        var earlyEnd = selectedDate.AddHours(4);

        var workStart = selectedDate.AddHours(11);
        var workEnd = selectedDate.AddDays(1);

        bool validEarly =
            startDateTime >= earlyStart &&
            end <= earlyEnd &&
            (startDateTime - earlyStart).TotalMinutes %
            settings.SlotMinutes == 0;

        bool validDay =
            startDateTime >= workStart &&
            end <= workEnd &&
            (startDateTime - workStart).TotalMinutes %
            settings.SlotMinutes == 0;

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

        bool validCustomer = await _db.Users.AnyAsync(u =>
            u.Id == userId &&
            u.Role == "User");

        if (!validCustomer ||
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

        var managerName = User.Identity?.Name ?? "CourtManager";

        var booking = new Booking
        {
            UserId = userId,
            StartDateTime = startDateTime,
            EndDateTime = end,
            Status = "Confirmed",
            BookingNumber = "TMP-" + Guid.NewGuid().ToString("N"),
            PaymentStatus = "Paid",
            PaidAmount =
                (decimal)(end - startDateTime).TotalHours *
                settings.PricePerHour,
            AdminNotes = "حجز يدوي بواسطة مسؤول الملعب",
            AdminActionBy = managerName,
            AdminActionAt = now
        };

        _db.Bookings.Add(booking);
        await _db.SaveChangesAsync();

        booking.BookingNumber =
            $"PP-{now.Year}-{booking.Id:00000}";

        await _db.SaveChangesAsync();

        TempData["Message"] = "تم تسجيل الحجز اليدوي وتأكيده.";

        return RedirectToAction(
            nameof(Index),
            new { date = selectedDate.ToString("yyyy-MM-dd") });
    }
}
