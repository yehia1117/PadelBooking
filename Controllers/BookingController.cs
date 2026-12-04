
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PadelBooking.Data;
using PadelBooking.Models;

namespace PadelBooking.Controllers;

[Authorize(Roles = "User")]
public class BookingController : Controller
{
    private readonly AppDbContext _db;

    public BookingController(AppDbContext db) => _db = db;

    private int UserId =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public async Task<IActionResult> Index(string? date)
    {
        var chosen = DateTime.TryParseExact(
            date,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed) ? parsed.Date : DateTime.Today;

        if (chosen < DateTime.Today)
            chosen = DateTime.Today;

        var s = await _db.CourtSettings.FirstOrDefaultAsync()
                ?? new CourtSettings();

        if (s.SlotMinutes <= 0)
            return BadRequest("إعدادات مدة الحجز غير صحيحة.");

        var dayStart = chosen;
        var dayEnd = chosen.AddDays(1);

        var slots = new List<DateTime>();

       bool isWorkingDay = (s.WorkingDays ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Contains(((int)chosen.DayOfWeek).ToString());

        if (isWorkingDay)
        {
            // من 12 منتصف الليل حتى 4 صباحاً
            var earlyStart = chosen;
            var earlyEnd = chosen.AddHours(4);

            for (var x = earlyStart;
                 x.AddMinutes(s.SlotMinutes) <= earlyEnd;
                 x = x.AddMinutes(s.SlotMinutes))
            {
                slots.Add(x);
            }

            // من 11 صباحاً حتى منتصف الليل
            var workStart = chosen.AddHours(11);

            for (var x = workStart;
                 x.AddMinutes(s.SlotMinutes) <= dayEnd;
                 x = x.AddMinutes(s.SlotMinutes))
            {
                slots.Add(x);
            }
        }

        var now = DateTime.Now;

        var booked = await _db.Bookings
            .Where(b =>
                b.StartDateTime < dayEnd &&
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
                b.StartDateTime < dayEnd &&
                b.EndDateTime > dayStart)
            .Select(b => new
            {
                b.StartDateTime,
                b.EndDateTime
            })
            .ToListAsync();

        ViewBag.Date = chosen.ToString("yyyy-MM-dd");
        ViewBag.Booked = booked;
        ViewBag.Blocked = blocked;
        ViewBag.Settings = s;

        return View(slots);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(DateTime startDateTime)
    {
        var s = await _db.CourtSettings.FirstOrDefaultAsync()
                ?? new CourtSettings();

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

        bool valid =
            isWorkingDay &&
            startDateTime >= now &&
            (validEarly || validDay);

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
            await _db.BlockedSlots.AnyAsync(b =>
                b.StartDateTime < end &&
                b.EndDateTime > startDateTime);

        if (!valid || conflict)
        {
            TempData["Message"] =
                "الموعد غير متاح أو تم حجزه بالفعل.";

            return RedirectToAction(
                nameof(Index),
                new { date = selectedDate.ToString("yyyy-MM-dd") });
        }

        var booking = new Booking
        {
            UserId = UserId,
            StartDateTime = startDateTime,
            EndDateTime = end,
            Status = "Pending",
            BookingNumber = "TMP-" + Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            ExpiresAt = null
        };

        _db.Bookings.Add(booking);

        try
        {
            await _db.SaveChangesAsync();

            booking.BookingNumber =
                $"PP-{booking.CreatedAt.Year}-{booking.Id:00000}";

            await _db.SaveChangesAsync();

            var phone = (s.ContactPhone ?? "01095672217").Trim();
            var waPhone = phone.StartsWith("0")
                ? "2" + phone
                : phone;

            var msg = Uri.EscapeDataString(
                $"مرحباً، تم طلب حجز ملعب Padel PIN. " +
                $"رقم الحجز: {booking.BookingNumber}. " +
                $"الموعد: {startDateTime:dd/MM/yyyy hh:mm tt}. " +
                "برجاء تحويل قيمة الحجز وإرسال صورة التحويل على واتساب الملعب لمراجعة الطلب وتأكيد الحجز بواسطة الإدارة.");

            TempData["Message"] =
                $"تم تسجيل طلبك برقم {booking.BookingNumber}. " +
                "موعدك محجوز لحين مراجعة الإدارة وتأكيد الحجز. " +
                "برجاء إرسال صورة التحويل على واتساب الملعب.";

            TempData["PaymentWhatsApp"] =
                $"https://wa.me/{waPhone}?text={msg}";
        }
        catch (DbUpdateException ex)
        {
            Console.WriteLine("BOOKING ERROR: " + ex);

            TempData["Message"] =
                "حدث خطأ أثناء تسجيل الحجز. برجاء المحاولة مرة أخرى.";
        }
        catch (Exception ex)
        {
            Console.WriteLine("GENERAL BOOKING ERROR: " + ex);

            TempData["Message"] =
                "حدث خطأ غير متوقع أثناء الحجز.";
        }

        return RedirectToAction(nameof(MyBookings));
    }

    public async Task<IActionResult> MyBookings()
    {
        var bookings = await _db.Bookings
            .Where(b => b.UserId == UserId)
            .OrderByDescending(b => b.StartDateTime)
            .ToListAsync();

        return View(bookings);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public IActionResult Cancel(int id) => Forbid();
}
