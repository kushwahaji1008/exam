using ExamService.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ExamService.Controllers.V1;

public partial class ExamSeriesController
{
    [HttpGet("eligible-teachers")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> GetEligibleTeachers(CancellationToken ct)
    {
        var userId = ExamAuthorizationHelper.GetUserId(User) ?? string.Empty;
        var role = ExamAuthorizationHelper.GetUserRole(User);
        var teachers = await _seriesService.GetEligibleTeachersForAdminAsync(userId, role, ct);
        return Ok(new { success = true, data = teachers });
    }

    [HttpGet("{seriesId}/teachers")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetSeriesTeachers(string seriesId, CancellationToken ct)
    {
        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam series not found." });

        var userId = ExamAuthorizationHelper.GetUserId(User);
        var role = ExamAuthorizationHelper.GetUserRole(User);
        if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, null, ct))
            return Forbid();

        var assignments = await _seriesService.GetSeriesTeachersAsync(series.SeriesId, ct);
        return Ok(new { success = true, data = assignments });
    }

    [HttpPost("{seriesId}/teachers")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> AssignTeacher(
        string seriesId,
        [FromBody] AssignSeriesTeacherRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var actorUserId = ExamAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var actorRole = ExamAuthorizationHelper.GetUserRole(User);

        var (success, statusCode, message, assignment) =
            await _seriesService.AssignOrUpdateSeriesTeacherAsync(seriesId, request, actorUserId, actorRole, ct);
        if (!success) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message, data = assignment });
    }

    [HttpPut("{seriesId}/teachers/{teacherUserId}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> UpdateSeriesTeacherPermissions(
        string seriesId,
        string teacherUserId,
        [FromBody] UpdateSeriesTeacherPermissionsRequest request,
        CancellationToken ct)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);
        var actorUserId = ExamAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var actorRole = ExamAuthorizationHelper.GetUserRole(User);

        var (success, statusCode, message, assignment) =
            await _seriesService.UpdateSeriesTeacherPermissionsAsync(seriesId, teacherUserId, request, actorUserId, actorRole, ct);
        if (!success) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message, data = assignment });
    }

    [HttpDelete("{seriesId}/teachers/{teacherUserId}")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<IActionResult> RemoveSeriesTeacher(
        string seriesId,
        string teacherUserId,
        [FromQuery] string? note = null,
        CancellationToken ct = default)
    {
        var actorUserId = ExamAuthorizationHelper.GetUserId(User) ?? "SYSTEM";
        var actorRole = ExamAuthorizationHelper.GetUserRole(User);

        var (success, statusCode, message) =
            await _seriesService.RemoveSeriesTeacherAsync(seriesId, teacherUserId, actorUserId, actorRole, note, ct);
        if (!success) return StatusCode(statusCode, new { success = false, message });
        return Ok(new { success = true, message });
    }

    [HttpGet("{seriesId}/teachers/history")]
    [Authorize(Roles = "Teacher,Admin,SuperAdmin")]
    public async Task<IActionResult> GetSeriesTeacherHistory(string seriesId, CancellationToken ct)
    {
        var series = await _seriesService.GetSeriesByIdAsync(seriesId);
        if (series == null) return NotFound(new { message = "Exam series not found." });

        var userId = ExamAuthorizationHelper.GetUserId(User);
        var role = ExamAuthorizationHelper.GetUserRole(User);
        if (!await _seriesService.CanUserManageSeriesAsync(series, userId, role, null, ct))
            return Forbid();

        var history = await _seriesService.GetSeriesTeacherHistoryAsync(series.SeriesId, ct);
        return Ok(new { success = true, data = history });
    }
}
