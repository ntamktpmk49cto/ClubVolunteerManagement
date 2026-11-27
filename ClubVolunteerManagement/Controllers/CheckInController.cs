using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using ClubVolunteerManagement.Data;
using ClubVolunteerManagement.Models;
using ClubVolunteerManagement.ViewModels;
using ClubVolunteerManagement.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QRCoder;
using ClosedXML.Excel;

namespace ClubVolunteerManagement.Controllers;

[Authorize]
public class CheckInController : Controller
{
    private readonly ApplicationDbContext _context;

    public CheckInController(ApplicationDbContext context)
    {
        _context = context;
    }

    // 1. TẠO PHIÊN ĐIỂM DANH (Admin hoặc Ban chủ nhiệm CLB)
    [Authorize(Roles = "Admin,ClubManager")]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateSession(int eventId)
    {
        if (!await AuthorizationHelper.CanManageEventAsync(_context, User, eventId))
            return Forbid();

        var eventItem = await _context.Events
            .FirstOrDefaultAsync(e => e.Id == eventId);

        if (eventItem == null)
            return NotFound("Không tìm thấy sự kiện.");

        if (!await AuthorizationHelper.CanManageEventAsync(_context, User, eventId))
        {
            return Forbid();
        }

        if (eventItem.Status != EventStatus.Published && eventItem.Status != EventStatus.InProgress)
        {
            TempData["Error"] = "Chỉ có thể tạo phiên điểm danh cho sự kiện đã công bố hoặc đang diễn ra.";
            return RedirectToAction("Details", "Events", new { id = eventId });
        }

        var now = DateTime.UtcNow;

        if (eventItem.EndAtUtc <= now)
        {
            TempData["Error"] = "Sự kiện đã kết thúc, không thể mở điểm danh.";
            return RedirectToAction("Details", "Events", new { id = eventId });
        }

        var existingSession = await _context.CheckInSessions
            .FirstOrDefaultAsync(s =>
                s.EventId == eventId &&
                s.IsOpen &&
                s.ClosedAtUtc == null);

        if (existingSession != null)
        {
            if (existingSession.TokenExpiresAtUtc.HasValue &&
                existingSession.TokenExpiresAtUtc.Value > now &&
                !string.IsNullOrWhiteSpace(existingSession.RawToken))
            {
                return RedirectToAction(nameof(ViewQr), new { eventId });
            }

            existingSession.IsOpen = false;
            existingSession.ClosedAtUtc = now;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        var session = new CheckInSession
        {
            EventId = eventId,
            OpenedAtUtc = now,
            IsOpen = true,
            RawToken = token,
            TokenHash = HashToken(token),
            TokenExpiresAtUtc = eventItem.EndAtUtc
        };

        _context.CheckInSessions.Add(session);
        await _context.SaveChangesAsync();

        TempData["Success"] = "Đã mở phiên điểm danh thành công!";
        return RedirectToAction(nameof(ViewQr), new { eventId });
    }

    // 2. XEM LẠI MÃ QR (Chỉ Admin hoặc Ban chủ nhiệm CLB)
    [HttpGet]
    public async Task<IActionResult> ViewQr(int eventId)
    {
        if (!await AuthorizationHelper.CanManageEventAsync(_context, User, eventId))
        {
            return Forbid();
        }

        var session = await _context.CheckInSessions
            .Include(s => s.Event)
            .FirstOrDefaultAsync(s =>
                s.EventId == eventId &&
                s.IsOpen &&
                s.ClosedAtUtc == null);

        if (session == null ||
            !session.TokenExpiresAtUtc.HasValue ||
            session.TokenExpiresAtUtc.Value <= DateTime.UtcNow ||
            string.IsNullOrWhiteSpace(session.RawToken))
        {
            TempData["Error"] = "Sự kiện hiện chưa mở phiên điểm danh hoặc phiên đã hết hạn.";
            return RedirectToAction("Details", "Events", new { id = eventId });
        }

        var checkInUrl = Url.Action(
            nameof(Attend),
            "CheckIn",
            new { sessionId = session.Id, token = session.RawToken },
            Request.Scheme);

        ViewBag.SessionId = session.Id;
        ViewBag.Token = session.RawToken;
        ViewBag.EventTitle = session.Event.Title;
        ViewBag.CheckInUrl = checkInUrl;
        ViewBag.ExpiresAt = session.TokenExpiresAtUtc.Value.AddHours(7).ToString("HH:mm - dd/MM/yyyy");

        return View(session);
    }

    // 3. TẠO HÌNH ẢNH MÃ QR (Công khai cho người có token hợp lệ)
    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> QrImage(int sessionId, string token)
    {
        var session = await _context.CheckInSessions
            .FirstOrDefaultAsync(s => s.Id == sessionId);

        if (!IsSessionValid(session, token))
        {
            return NotFound("Phiên điểm danh không hợp lệ hoặc đã hết hạn.");
        }

        var url = Url.Action(
            nameof(Attend),
            "CheckIn",
            new { sessionId, token },
            Request.Scheme);

        if (string.IsNullOrEmpty(url))
            return BadRequest();

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        var qr = new PngByteQRCode(data);
        var png = qr.GetGraphic(10);

        return File(png, "image/png");
    }

    // 4. MÀN HÌNH XÁC NHẬN ĐIỂM DANH (Sinh viên quét mã QR)
    [AllowAnonymous]
    [HttpGet]
    public async Task<IActionResult> Attend(int sessionId, string token)
    {
        var session = await _context.CheckInSessions
            .Include(s => s.Event)
            .FirstOrDefaultAsync(s => s.Id == sessionId);

        if (!IsSessionValid(session, token))
        {
            return BadRequest("Mã QR không hợp lệ hoặc đã hết hạn.");
        }

        ViewBag.SessionId = sessionId;
        ViewBag.Token = token;
        ViewBag.EventTitle = session!.Event.Title;

        return View();
    }

    // 5. XÁC NHẬN ĐIỂM DANH & CỘNG GIỜ TÌNH NGUYỆN
    [HttpPost]
    [ValidateAntiForgeryToken]
    [ActionName("Attend")]
    public async Task<IActionResult> AttendConfirm(int sessionId, string token)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId))
        {
            return Challenge();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();

        var session = await _context.CheckInSessions
            .Include(s => s.Event)
            .FirstOrDefaultAsync(s => s.Id == sessionId);

        if (!IsSessionValid(session, token))
        {
            return BadRequest("Mã QR không hợp lệ hoặc đã hết hạn.");
        }

        var eventId = session!.EventId;

        var registered = await _context.EventRegistrations
            .AnyAsync(r => r.EventId == eventId &&
                           r.UserId == userId &&
                           r.Status == RegistrationStatus.Confirmed);

        if (!registered)
        {
            return BadRequest("Bạn chưa được duyệt đăng ký tham gia sự kiện này.");
        }

        var alreadyCheckedIn = await _context.Attendances
            .AnyAsync(a => a.EventId == eventId && a.UserId == userId);

        if (alreadyCheckedIn)
        {
            return BadRequest("Bạn đã điểm danh sự kiện này rồi, không thể điểm danh lại.");
        }

        var attendance = new Attendance
        {
            EventId = eventId,
            UserId = userId,
            CheckInSessionId = sessionId,
            CheckedInAtUtc = DateTime.UtcNow,
            IsValid = true
        };

        _context.Attendances.Add(attendance);
        await _context.SaveChangesAsync();

        var hours = session.Event.VolunteerHours;
        if (hours > 0 && session.Event.Type == EventType.Volunteer)
        {
            var volunteerHour = new VolunteerHour
            {
                AttendanceId = attendance.Id,
                UserId = userId,
                EventId = eventId,
                Hours = hours,
                GrantedAtUtc = DateTime.UtcNow
            };

            _context.VolunteerHours.Add(volunteerHour);
            await _context.SaveChangesAsync();
        }

        await transaction.CommitAsync();

        TempData["Success"] = $"Điểm danh thành công! Bạn được cộng {hours} giờ tình nguyện.";
        return RedirectToAction("Details", "Events", new { id = eventId });
    }

    // 6. ĐÓNG PHIÊN ĐIỂM DANH
    [Authorize(Roles = "Admin,ClubManager")]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CloseSession(int sessionId)
    {
        var session = await _context.CheckInSessions
            .Include(s => s.Event)
            .FirstOrDefaultAsync(s => s.Id == sessionId);

        if (session == null)
            return NotFound();

        if (!await AuthorizationHelper.CanManageEventAsync(_context, User, session.EventId))
        {
            return Forbid();
        }

        if (!session.IsOpen || session.ClosedAtUtc != null)
        {
            TempData["Error"] = "Phiên điểm danh đã được đóng trước đó.";
            return RedirectToAction("Details", "Events", new { id = session.EventId });
        }

        session.IsOpen = false;
        session.ClosedAtUtc = DateTime.UtcNow;

        await _context.SaveChangesAsync();

        TempData["Success"] = "Đã đóng phiên điểm danh thành công.";
        return RedirectToAction("Details", "Events", new { id = session.EventId });
    }

    // 7. XEM DANH SÁCH ĐIỂM DANH & XUẤT EXCEL
    [HttpGet]
    public async Task<IActionResult> AttendanceList(int eventId, string? status, string? searchString)
    {
        if (!await AuthorizationHelper.CanManageEventAsync(_context, User, eventId))
            return Forbid();

        var viewModel = await BuildEventAttendanceViewModelAsync(eventId);
        if (viewModel == null)
            return NotFound("Không tìm thấy sự kiện.");

        // Lọc theo trạng thái điểm danh
        if (status == "checked")
        {
            viewModel.Students = viewModel.Students.Where(s => s.IsCheckedIn).ToList();
        }
        else if (status == "unchecked")
        {
            viewModel.Students = viewModel.Students.Where(s => !s.IsCheckedIn).ToList();
        }

        // Lọc theo từ khóa (MSSV, Họ tên, Gmail)
        if (!string.IsNullOrWhiteSpace(searchString))
        {
            var keyword = searchString.Trim().ToLower();
            viewModel.Students = viewModel.Students.Where(s =>
                s.StudentCode.ToLower().Contains(keyword) ||
                s.FullName.ToLower().Contains(keyword) ||
                s.Email.ToLower().Contains(keyword)
            ).ToList();
        }

        ViewBag.CurrentStatus = status ?? "all";
        ViewBag.CurrentSearch = searchString;

        return View(viewModel);
    }

    [HttpGet]
    public async Task<IActionResult> ExportAttendanceExcel(int eventId, string? status, string? searchString)
    {
        if (!await AuthorizationHelper.CanManageEventAsync(_context, User, eventId))
            return Forbid();

        var viewModel = await BuildEventAttendanceViewModelAsync(eventId);
        if (viewModel == null)
            return NotFound("Không tìm thấy sự kiện.");

        var students = viewModel.Students.AsEnumerable();

        if (status == "checked")
            students = students.Where(s => s.IsCheckedIn);
        else if (status == "unchecked")
            students = students.Where(s => !s.IsCheckedIn);

        if (!string.IsNullOrWhiteSpace(searchString))
        {
            var keyword = searchString.Trim().ToLower();
            students = students.Where(s =>
                s.StudentCode.ToLower().Contains(keyword) ||
                s.FullName.ToLower().Contains(keyword) ||
                s.Email.ToLower().Contains(keyword)
            );
        }

        var exportList = students.ToList();

        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("DanhSachDiemDanh");

        ws.Cell(1, 1).Value = $"DANH SÁCH ĐIỂM DANH SỰ KIỆN: {viewModel.EventTitle.ToUpper()}";
        ws.Range("A1:E1").Merge();
        ws.Cell(1, 1).Style.Font.Bold = true;
        ws.Cell(1, 1).Style.Font.FontSize = 14;
        ws.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        string filterLabel = status switch
        {
            "checked" => "Đã điểm danh",
            "unchecked" => "Chưa điểm danh",
            _ => "Tất cả sinh viên"
        };
        ws.Cell(2, 1).Value = $"Bộ lọc: {filterLabel} | Tổng số xuất: {exportList.Count}/{viewModel.TotalRegistered} sinh viên";
        ws.Range("A2:E2").Merge();
        ws.Cell(2, 1).Style.Font.Italic = true;
        ws.Cell(2, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        string[] headers = { "STT", "Mã số SV", "Họ và tên", "Gmail", "Trạng thái" };
        for (int i = 0; i < headers.Length; i++)
        {
            var cell = ws.Cell(4, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#0d6efd");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        int row = 5;
        for (int i = 0; i < exportList.Count; i++)
        {
            var sv = exportList[i];
            ws.Cell(row, 1).Value = i + 1;
            ws.Cell(row, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 2).Value = sv.StudentCode;
            ws.Cell(row, 3).Value = sv.FullName;
            ws.Cell(row, 4).Value = sv.Email;
            ws.Cell(row, 5).Value = sv.IsCheckedIn ? "Đã điểm danh" : "Chưa điểm danh";
            ws.Cell(row, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(row, 5).Style.Font.FontColor = sv.IsCheckedIn
                ? XLColor.FromHtml("#198754")
                : XLColor.FromHtml("#dc3545");
            row++;
        }

        var dataRange = ws.Range(4, 1, Math.Max(4, row - 1), 5);
        dataRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        dataRange.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        ws.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        var fileName = $"DiemDanh_SuKien_{eventId}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";

        return File(
            stream.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    private async Task<EventAttendanceViewModel?> BuildEventAttendanceViewModelAsync(int eventId)
    {
        var eventItem = await _context.Events.FirstOrDefaultAsync(e => e.Id == eventId);
        if (eventItem == null)
            return null;

        var registrations = await _context.EventRegistrations
            .Include(r => r.User)
            .Where(r => r.EventId == eventId && r.Status == RegistrationStatus.Confirmed)
            .ToListAsync();

        var checkedInUserIds = await _context.Attendances
            .Where(a => a.EventId == eventId)
            .Select(a => a.UserId)
            .ToListAsync();

        var studentList = registrations.Select(r => new AttendanceStudentViewModel
        {
            StudentCode = r.User.StudentCode ?? "",
            FullName = r.User.FullName ?? "",
            Email = r.User.Email ?? "",
            IsCheckedIn = checkedInUserIds.Contains(r.UserId)
        }).OrderBy(s => s.StudentCode).ToList();

        return new EventAttendanceViewModel
        {
            EventId = eventId,
            EventTitle = eventItem.Title,
            TotalRegistered = studentList.Count,
            TotalCheckedIn = studentList.Count(s => s.IsCheckedIn),
            Students = studentList
        };
    }

    // 8. HÀM BẢO MẬT TOKEN
    private static string HashToken(string token)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private static bool TokenMatches(string token, string expectedHash)
    {
        try
        {
            var actual = Convert.FromHexString(HashToken(token));
            var expected = Convert.FromHexString(expectedHash);

            return actual.Length == expected.Length &&
                   CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsSessionValid(CheckInSession? session, string token)
    {
        return session != null &&
               session.IsOpen &&
               session.ClosedAtUtc == null &&
               session.TokenExpiresAtUtc.HasValue &&
               session.TokenExpiresAtUtc.Value > DateTime.UtcNow &&
               !string.IsNullOrWhiteSpace(session.TokenHash) &&
               TokenMatches(token, session.TokenHash);
    }
}