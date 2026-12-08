using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using WalletService.Services;

namespace WalletService.Controllers.V1
{
    [ApiController]
    [Route("api/v1/[controller]")]
    [Authorize]
    public class WalletController : ControllerBase
    {
        private readonly WalletManager _walletManager;
        private readonly IWalletReferralService? _referralService;
        private readonly IWalletUserDirectory? _userDirectory;
        private readonly IStaffScopeAuthorizationPort? _scopeAuth;

        public WalletController(
            WalletManager walletManager,
            IWalletReferralService? referralService = null,
            IWalletUserDirectory? userDirectory = null,
            IStaffScopeAuthorizationPort? scopeAuth = null)
        {
            _walletManager = walletManager;
            _referralService = referralService;
            _userDirectory = userDirectory;
            _scopeAuth = scopeAuth;
        }

        private string? GetCallerId() =>
            User.FindFirst("userId")?.Value ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        private bool CallerIsSuperAdmin() => User.IsInRole("SuperAdmin");

        [HttpGet("balance")]
        public async Task<IActionResult> GetMyBalance()
        {
            var userId = User.FindFirst("userId")?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var wallet = await _walletManager.GetBalanceAsync(userId);
            return Ok(new { balance = wallet.Balance, updatedAt = wallet.UpdatedAt });
        }

        [HttpGet("transactions")]
        public async Task<IActionResult> GetMyTransactions(
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? type = null)
        {
            var userId = User.FindFirst("userId")?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var (items, total) = await _walletManager.GetTransactionsAsync(userId, page, pageSize, type);
            return Ok(new
            {
                totalRecords = total,
                page = Math.Max(1, page),
                pageSize = Math.Clamp(pageSize, 1, 100),
                transactions = items
            });
        }

        [HttpGet("referral")]
        public async Task<IActionResult> GetMyReferralSummary()
        {
            var userId = User.FindFirst("userId")?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            string referralCode = string.Empty;
            bool canApplyReferralCode = false;
            string? referredByCode = null;
            bool referralRewarded = false;

            if (_referralService != null)
            {
                (referralCode, canApplyReferralCode, referredByCode, referralRewarded) =
                    await _referralService.GetReferralStatusAsync(userId);
            }

            var (asReferrer, asReferred) = await _walletManager.GetReferralDataAsync(userId);
            decimal totalEarned = asReferrer.Sum(r => r.ReferrerCoins) + (asReferred?.ReferredCoins ?? 0m);

            return Ok(new
            {
                referralCode,
                rewardPerReferral = WalletManager.ReferralRewardCoins,
                totalReferrals = asReferrer.Count,
                totalCoinsEarned = totalEarned,
                referredByCode = referredByCode ?? asReferred?.ReferralCode,
                welcomeBonusEarned = asReferred?.ReferredCoins ?? (referralRewarded ? WalletManager.ReferralRewardCoins : 0m),
                canApplyReferralCode = canApplyReferralCode && asReferred == null,
                referrals = asReferrer.Select(r => new
                {
                    r.Id,
                    r.ReferredUserId,
                    r.ReferredUserName,
                    r.ReferralCode,
                    coinsEarned = r.ReferrerCoins,
                    rewardedAt = r.CreatedAt
                })
            });
        }

        [HttpPost("referral/apply")]
        public async Task<IActionResult> ApplyReferralCode([FromBody] ApplyReferralRequest request)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);
            var userId = User.FindFirst("userId")?.Value;
            if (string.IsNullOrEmpty(userId)) return Unauthorized();
            if (_referralService == null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Referral service is unavailable." });

            var (success, message, appliedCode) = await _referralService.ApplyReferralCodeAsync(userId, request.ReferralCode);
            if (!success)
                return BadRequest(new { message });

            var wallet = await _walletManager.GetBalanceAsync(userId);
            return Ok(new
            {
                message,
                appliedCode,
                rewardCoins = WalletManager.ReferralRewardCoins,
                balance = wallet.Balance
            });
        }

        [HttpGet("admin/user/{userId}")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> AdminGetUserWallet(string userId, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return BadRequest(new { message = "User ID is required." });

            if (_userDirectory != null && !await _userDirectory.UserExistsAsync(userId))
                return NotFound(new { message = "Target user not found." });

            if (!CallerIsSuperAdmin())
            {
                var targetRole = _userDirectory != null
                    ? await _userDirectory.GetUserRoleAsync(userId)
                    : null;
                if (targetRole is "Admin" or "SuperAdmin" && !string.Equals(userId, GetCallerId(), StringComparison.Ordinal))
                    return Forbid();

                if (_scopeAuth != null && targetRole is not ("Student" or "Teacher") &&
                    !await _scopeAuth.CanAccessTargetUserAsync(userId, GetCallerId(), "Admin"))
                {
                    return Forbid();
                }
            }

            var wallet = await _walletManager.GetBalanceAsync(userId);
            var (items, total) = await _walletManager.GetTransactionsAsync(userId, page, pageSize);
            return Ok(new
            {
                userId,
                balance = wallet.Balance,
                updatedAt = wallet.UpdatedAt,
                totalTransactions = total,
                transactions = items
            });
        }

        [HttpPost("admin/credit")]
        [Authorize(Roles = "Admin,SuperAdmin")]
        public async Task<IActionResult> AdminCreditCoins([FromBody] AdminCreditCoinsRequest request, CancellationToken cancellationToken = default)
        {
            if (!ModelState.IsValid) return BadRequest(ModelState);

            var adminUserId = User.FindFirst("userId")?.Value ?? "ADMIN";
            var targetUserId = request.UserId.Trim();

            if (_userDirectory != null && !await _userDirectory.UserExistsAsync(targetUserId, cancellationToken))
                return NotFound(new { message = $"User '{targetUserId}' not found." });

            if (!CallerIsSuperAdmin())
            {
                var targetRole = _userDirectory != null
                    ? await _userDirectory.GetUserRoleAsync(targetUserId, cancellationToken)
                    : null;
                if (targetRole is "Admin" or "SuperAdmin" && !string.Equals(targetUserId, adminUserId, StringComparison.Ordinal))
                    return Forbid();

                if (_scopeAuth != null && targetRole is not ("Student" or "Teacher") &&
                    !await _scopeAuth.CanAccessTargetUserAsync(targetUserId, adminUserId, "Admin", cancellationToken))
                {
                    return Forbid();
                }
            }

            var idempotencyKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? request.IdempotencyKey.Trim()
                : $"ADMIN_GRANT_{adminUserId}_{targetUserId}_{Guid.NewGuid():N}";
            var reason = string.IsNullOrWhiteSpace(request.Reason)
                ? $"Credited by administrator ({adminUserId})"
                : request.Reason.Trim();

            var (success, message) = await _walletManager.CreditAsync(
                targetUserId,
                request.Amount,
                idempotencyKey,
                adminUserId,
                reason,
                "AdminGrant");

            if (!success)
                return BadRequest(new { message });

            if (_userDirectory != null)
            {
                try
                {
                    await _userDirectory.NotifyCoinsGrantedAsync(targetUserId, request.Amount, adminUserId, reason, cancellationToken);
                }
                catch
                {
                    // Non-blocking notification failure must not roll back committed wallet credit
                }
            }

            var wallet = await _walletManager.GetBalanceAsync(targetUserId);
            return Ok(new
            {
                message,
                userId = targetUserId,
                creditedAmount = request.Amount,
                balance = wallet.Balance
            });
        }
    }

    public class ApplyReferralRequest
    {
        [Required]
        public string ReferralCode { get; set; } = string.Empty;
    }

    public class AdminCreditCoinsRequest
    {
        [Required]
        public string UserId { get; set; } = string.Empty;

        [Range(1, 1000000)]
        public decimal Amount { get; set; }

        public string Reason { get; set; } = string.Empty;
        public string? IdempotencyKey { get; set; }
    }
}
