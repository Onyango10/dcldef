using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NCBA.DCL.Data;
using NCBA.DCL.DTOs;
using NCBA.DCL.Helpers;
using NCBA.DCL.Models;
using NCBA.DCL.Services;
using System.Security.Claims;

namespace NCBA.DCL.Controllers;

[ApiController]
[Route("api/admin/auth")]
public class AuthController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly JwtTokenGenerator _tokenGenerator;
    private readonly IMFAService _mfaService;
    private readonly ISSOService _ssoService;
    private readonly IEmailService _emailService;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        ApplicationDbContext context,
        JwtTokenGenerator tokenGenerator,
        IMFAService mfaService,
        ISSOService ssoService,
        IEmailService emailService,
        ILogger<AuthController> logger)
    {
        _context = context;
        _tokenGenerator = tokenGenerator;
        _mfaService = mfaService;
        _ssoService = ssoService;
        _emailService = emailService;
        _logger = logger;
    }

    [HttpPost("register")]
    public async Task<IActionResult> RegisterAdmin([FromBody] RegisterAdminRequest request)
    {
        try
        {
            var exists = await _context.Users.AnyAsync(u => u.Email == request.Email);
            if (exists)
            {
                return BadRequest(new { message = "Admin already exists" });
            }

            var admin = new User
            {
                Id = Guid.NewGuid(),
                Name = request.Name,
                Email = request.Email,
                Password = PasswordHasher.HashPassword(request.Password),
                Role = UserRole.Admin,
                Active = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _context.Users.Add(admin);
            await _context.SaveChangesAsync();

            return StatusCode(201, new
            {
                message = "Admin registered successfully",
                user = new UserResponse
                {
                    Id = admin.Id,
                    Name = admin.Name,
                    Email = admin.Email,
                    Role = admin.Role.ToString(),
                    IsMFAEnabled = false
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registering admin");
            return StatusCode(500, new { message = "Internal server error" });
        }
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        try
        {
            var user = await _context.Users
                .Include(u => u.MFASetup)
                .FirstOrDefaultAsync(u => u.Email == request.Email);

            if (user == null)
            {
                return NotFound(new { message = "User not found" });
            }

            if (!user.Active)
            {
                return StatusCode(403, new { message = "Account deactivated" });
            }

            if (!PasswordHasher.VerifyPassword(request.Password, user.Password))
            {
                await _mfaService.LogMFAAttemptAsync(user.Id, "PASSWORD", false, "Invalid password", GetClientIp());
                return Unauthorized(new { message = "Invalid credentials" });
            }

            // Check if MFA is enabled and required
            if (user.IsMFAEnabled && user.IsMFARequired && string.IsNullOrWhiteSpace(request.MFAToken))
            {
                // Generate MFA session token
                var mfaSessionToken = GenerateMFASessionToken(user.Id);

                return Ok(new LoginResponse
                {
                    IsMFARequired = true,
                    MFASessionToken = mfaSessionToken,
                    User = null,
                    Token = null
                });
            }

            // If MFA token is provided, verify it
            if (!string.IsNullOrWhiteSpace(request.MFAToken))
            {
                var isValidTotp = await _mfaService.VerifyTotpCodeAsync(user.MFASetup?.TotpSecret ?? "", request.MFAToken);
                var isValidBackupCode = await _mfaService.VerifyBackupCodeAsync(user.Id, request.MFAToken);

                if (!isValidTotp && !isValidBackupCode)
                {
                    await _mfaService.LogMFAAttemptAsync(user.Id, "TOTP", false, "Invalid MFA token", GetClientIp());
                    return Unauthorized(new { message = "Invalid MFA token" });
                }

                await _mfaService.LogMFAAttemptAsync(user.Id, "TOTP", true, null, GetClientIp());
            }

            var token = _tokenGenerator.GenerateToken(user);

            // Log login activity
            var log = new UserLog
            {
                Id = Guid.NewGuid(),
                Action = "LOGIN",
                TargetUserId = user.Id,
                TargetEmail = user.Email,
                PerformedById = user.Id,
                PerformedByEmail = user.Email,
                Timestamp = DateTime.UtcNow
            };
            _context.UserLogs.Add(log);
            await _context.SaveChangesAsync();

            return Ok(new LoginResponse
            {
                Token = token,
                IsMFARequired = false,
                User = new UserResponse
                {
                    Id = user.Id,
                    Name = user.Name,
                    Email = user.Email,
                    Role = user.Role.ToString(),
                    IsMFAEnabled = user.IsMFAEnabled
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during login");
            return StatusCode(500, new { message = ex.Message });
        }
    }

    // ==================== MFA Endpoints ====================

    [Authorize]
    [HttpPost("mfa/setup")]
    public async Task<IActionResult> SetupMFA([FromBody] SetupMFARequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            // Generate TOTP secret
            var (secret, qrCodeUrl) = await _mfaService.GenerateTotpSecretAsync(user);

            // Generate session token for verification
            var sessionToken = GenerateMFASessionToken(userId);

            return Ok(new SetupMFAResponse
            {
                QRCodeUrl = qrCodeUrl,
                Secret = secret,
                SessionToken = sessionToken,
                Instructions = "Use an authenticator app (Google Authenticator, Authy, Microsoft Authenticator) to scan the QR code or enter the secret manually."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting up MFA");
            return StatusCode(500, new { message = "Error setting up MFA" });
        }
    }

    [Authorize]
    [HttpPost("mfa/verify-setup")]
    public async Task<IActionResult> VerifyMFASetup([FromBody] VerifyMFASetupRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();

            // Verify the TOTP code against the session token
            var (isValid, backupCodes) = await _mfaService.VerifyAndEnableMFAAsync(userId, request.TOTPCode, request.SessionToken);

            if (!isValid)
            {
                await _mfaService.LogMFAAttemptAsync(userId, "SETUP", false, "Invalid TOTP code", GetClientIp());
                return BadRequest(new { message = "Invalid TOTP code. Please try again." });
            }

            await _mfaService.LogMFAAttemptAsync(userId, "SETUP", true, null, GetClientIp());

            return Ok(new VerifyMFAResponse
            {
                IsVerified = true,
                BackupCodes = backupCodes,
                Message = "MFA has been successfully enabled. Save your backup codes in a secure location."
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying MFA setup");
            return StatusCode(500, new { message = "Error verifying MFA setup" });
        }
    }

    [Authorize]
    [HttpPost("mfa/disable")]
    public async Task<IActionResult> DisableMFA([FromBody] DisableMFARequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            // Verify password before disabling MFA
            if (!PasswordHasher.VerifyPassword(request.Password, user.Password))
            {
                return Unauthorized(new { message = "Invalid password" });
            }

            var success = await _mfaService.DisableMFAAsync(userId);

            if (!success)
                return BadRequest(new { message = "Failed to disable MFA" });

            return Ok(new { message = "MFA has been disabled" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disabling MFA");
            return StatusCode(500, new { message = "Error disabling MFA" });
        }
    }

    [Authorize]
    [HttpPost("mfa/backup-codes")]
    public async Task<IActionResult> GenerateBackupCodes([FromBody] GenerateBackupCodesRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var codes = await _mfaService.GenerateBackupCodesAsync(userId);

            return Ok(new GenerateBackupCodesResponse { BackupCodes = codes });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating backup codes");
            return StatusCode(500, new { message = "Error generating backup codes" });
        }
    }

    [Authorize]
    [HttpGet("mfa/status")]
    public async Task<IActionResult> GetMFAStatus()
    {
        try
        {
            var userId = GetCurrentUserId();
            var mfaSetup = await _context.MFASetups.FindAsync(userId);
            var trustedDevices = await _mfaService.GetTrustedDevicesAsync(userId);

            return Ok(new MFAStatusResponse
            {
                IsMFAEnabled = mfaSetup?.IsActive ?? false,
                IsTotpEnabled = mfaSetup?.IsTotpEnabled ?? false,
                IsBackupCodesEnabled = mfaSetup?.IsBackupCodesEnabled ?? false,
                EnabledAt = mfaSetup?.EnabledAt,
                LastTestedAt = mfaSetup?.LastTestedAt,
                TrustedDevices = trustedDevices.Select(td => new TrustedDeviceResponse
                {
                    Id = td.Id,
                    DeviceName = td.DeviceName ?? "Unknown Device",
                    DeviceType = td.DeviceType ?? "Unknown",
                    LastUsedAt = td.LastUsedAt,
                    IsActive = td.IsActive
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting MFA status");
            return StatusCode(500, new { message = "Error getting MFA status" });
        }
    }

    [Authorize]
    [HttpPost("mfa/trust-device")]
    public async Task<IActionResult> TrustDevice([FromBody] TrustedDeviceRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var device = await _mfaService.AddTrustedDeviceAsync(userId, request.DeviceFingerprint, request.DeviceName);

            return Ok(new TrustedDeviceResponse
            {
                Id = device.Id,
                DeviceName = device.DeviceName ?? "Unknown",
                DeviceType = device.DeviceType ?? "Unknown",
                LastUsedAt = device.LastUsedAt,
                IsActive = device.IsActive
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error trusting device");
            return StatusCode(500, new { message = "Error trusting device" });
        }
    }

    // ==================== SSO Endpoints ====================

    [HttpGet("sso/providers")]
    public async Task<IActionResult> GetSSOProviders()
    {
        try
        {
            var providers = await _ssoService.GetEnabledProvidersAsync();

            return Ok(new SSOStatusResponse
            {
                AvailableProviders = providers.Select(p => new SSOProviderSetupDto
                {
                    Id = p.Id,
                    ProviderName = p.ProviderName,
                    DisplayName = p.DisplayName,
                    ProviderType = p.ProviderType,
                    IsEnabled = p.IsEnabled,
                    IconUrl = p.IconUrl,
                    DisplayOrder = p.DisplayOrder
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting SSO providers");
            return StatusCode(500, new { message = "Error retrieving SSO providers" });
        }
    }

    [HttpPost("sso/authorize")]
    public async Task<IActionResult> InitializeSSOLogin([FromBody] SSOLoginInitializeRequest request)
    {
        try
        {
            var provider = await _context.SSOProviders.FindAsync(request.SSOProviderId);
            if (provider == null || !provider.IsEnabled)
                return NotFound(new { message = "SSO provider not found or disabled" });

            var authUrl = await _ssoService.GenerateAuthorizationUrlAsync(
                request.SSOProviderId,
                request.RedirectUri ?? $"{Request.Scheme}://{Request.Host}/auth/sso/callback",
                request.State
            );

            return Ok(new SSOLoginInitializeResponse { AuthorizationUrl = authUrl });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error initializing SSO login");
            return StatusCode(500, new { message = "Error with SSO initialization" });
        }
    }

    [HttpPost("sso/callback")]
    public async Task<IActionResult> HandleSSOCallback([FromBody] SSOCallbackRequest request)
    {
        try
        {
            var (success, user, isNewUser, message) = await _ssoService.HandleCallbackAsync(
                request.SSOProviderId,
                request.Code,
                request.State
            );

            if (!success)
                return BadRequest(new { message });

            var token = _tokenGenerator.GenerateToken(user);

            return Ok(new SSOCallbackResponse
            {
                Token = token,
                IsNewUser = isNewUser,
                User = new UserResponse
                {
                    Id = user.Id,
                    Name = user.Name,
                    Email = user.Email,
                    Role = user.Role.ToString(),
                    IsMFAEnabled = user.IsMFAEnabled
                },
                Message = message
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling SSO callback");
            return StatusCode(500, new { message = "Error processing SSO login" });
        }
    }

    [Authorize]
    [HttpPost("sso/link")]
    public async Task<IActionResult> LinkSSOAccount([FromBody] LinkSSOAccountRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var provider = await _context.SSOProviders.FindAsync(request.SSOProviderId);

            if (provider == null)
                return NotFound(new { message = "SSO provider not found" });

            // Handle SSO callback to get user info, then link
            var (success, user, isNewUser, message) = await _ssoService.HandleCallbackAsync(
                request.SSOProviderId,
                request.Code
            );

            if (!success)
                return BadRequest(new { message });

            return Ok(new { message = "SSO account linked successfully" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error linking SSO account");
            return StatusCode(500, new { message = "Error linking SSO account" });
        }
    }

    [Authorize]
    [HttpPost("sso/unlink")]
    public async Task<IActionResult> UnlinkSSOAccount([FromBody] UnlinkSSOAccountRequest request)
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            // Verify password
            if (!PasswordHasher.VerifyPassword(request.Password, user.Password))
                return Unauthorized(new { message = "Invalid password" });

            var success = await _ssoService.UnlinkAccountAsync(userId, request.SSOProviderId);

            if (!success)
                return BadRequest(new { message = "Failed to unlink SSO account" });

            return Ok(new { message = "SSO account unlinked successfully" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error unlinking SSO account");
            return StatusCode(500, new { message = "Error unlinking SSO account" });
        }
    }

    [Authorize]
    [HttpGet("sso/connections")]
    public async Task<IActionResult> GetSSOConnections()
    {
        try
        {
            var userId = GetCurrentUserId();
            var connections = await _ssoService.GetUserConnectionsAsync(userId);

            return Ok(new SSOStatusResponse
            {
                LinkedAccounts = connections.Select(c => new SSOConnectionResponse
                {
                    Id = c.Id,
                    SSOProviderId = c.SSOProviderId,
                    ProviderName = c.Provider.ProviderName,
                    ProviderEmail = c.ProviderEmail ?? "",
                    ConnectedAt = c.CreatedAt
                }).ToList()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting SSO connections");
            return StatusCode(500, new { message = "Error retrieving SSO connections" });
        }
    }

    // ==================== Helper Methods ====================

    private Guid GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier) ?? User.FindFirst("id");
        return Guid.Parse(userIdClaim?.Value ?? Guid.Empty.ToString());
    }

    private string GetClientIp()
    {
        return Request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "Unknown";
    }

    private string GenerateMFASessionToken(Guid userId)
    {
        // Create a temporary session token that includes user ID and expiry
        var tokenString = $"{userId}:{DateTime.UtcNow.AddMinutes(15).Ticks}";
        return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(tokenString));
    }

    // ==================== Enhanced Security Endpoints ====================

    /// <summary>
    /// Logout endpoint with email verification
    /// Sends verification code to user's email and logs the action
    /// </summary>
    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        try
        {
            var userId = GetCurrentUserId();
            var user = await _context.Users.FindAsync(userId);

            if (user == null)
                return NotFound(new { message = "User not found" });

            // Generate secure 6-digit verification code
            var verificationCode = GenerateSecureCode(6);
            var verificationCodeHash = HashCode(verificationCode);

            // Create logout session with verification
            var logoutSession = new LogoutSession
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Code = verificationCodeHash,
                IpAddress = GetClientIp(),
                UserAgent = Request.Headers["User-Agent"].ToString(),
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1),
                IsVerified = false
            };

            // Persist logout session and user log.
            var userLog = new UserLog
            {
                Id = Guid.NewGuid(),
                Action = "LOGOUT",
                TargetUserId = userId,
                TargetEmail = user.Email,
                PerformedById = userId,
                PerformedByEmail = user.Email,
                Timestamp = DateTime.UtcNow
            };

            _context.LogoutSessions.Add(logoutSession);
            _context.UserLogs.Add(userLog);
            await _context.SaveChangesAsync();

            // Send logout verification email
            await _emailService.SendLogoutVerificationEmailAsync(
                user.Email,
                user.Name,
                verificationCode,
                logoutSession.IpAddress ?? "Unknown",
                logoutSession.UserAgent ?? "Unknown"
            );

            _logger.LogInformation($"User {user.Email} initiated logout with verification code sent");

            return Ok(new
            {
                message = "Logout initiated. Verification code sent to your email.",
                sessionId = logoutSession.Id,
                expiresIn = 3600 // 1 hour in seconds
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during logout");
            return StatusCode(500, new { message = "Error during logout" });
        }
    }

    /// <summary>
    /// Verify logout with email code
    /// Completes the logout process after email verification
    /// </summary>
    [HttpPost("verify-logout")]
    public async Task<IActionResult> VerifyLogout([FromBody] VerifyLogoutRequest request)
    {
        try
        {
            // Find the logout session
            var logoutSession = await _context.LogoutSessions
                .Include(ls => ls.User)
                .FirstOrDefaultAsync(ls => 
                    ls.Id == request.SessionId && 
                    !ls.IsVerified && 
                    ls.ExpiresAt > DateTime.UtcNow);

            if (logoutSession == null)
                return BadRequest(new { message = "Invalid or expired logout session" });

            // Verify the code
            var isValidCode = VerifyCode(request.Code, logoutSession.Code);
            if (!isValidCode)
            {
                _logger.LogWarning($"Invalid logout verification code attempt for session {request.SessionId}");
                return BadRequest(new { message = "Incorrect verification code" });
            }

            // Mark session as verified
            logoutSession.IsVerified = true;
            logoutSession.VerifiedAt = DateTime.UtcNow;

            // Optional: Invalidate all tokens for this user (implement token blacklist)
            // await InvalidateUserTokensAsync(logoutSession.UserId);

            await _context.SaveChangesAsync();

            _logger.LogInformation($"Logout verified for user {logoutSession.User?.Email}");

            return Ok(new
            {
                message = "Logout verified successfully. You have been logged out.",
                verifiedAt = DateTime.UtcNow
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying logout");
            return StatusCode(500, new { message = "Error verifying logout" });
        }
    }

    /// <summary>
    /// Send email verification code
    /// Used during registration or email change
    /// </summary>
    [HttpPost("send-email-verification")]
    public async Task<IActionResult> SendEmailVerificationCode([FromBody] SendEmailVerificationRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.Email))
                return BadRequest(new { message = "Email is required" });

            // Check if email is already verified
            var existingUser = await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);
            if (existingUser?.EmailVerified == true)
                return BadRequest(new { message = "Email is already verified" });

            // Generate 6-digit verification code
            var verificationCode = GenerateSecureCode(6);
            var verificationCodeHash = HashCode(verificationCode);

            // Create email verification record
            var emailVerification = new EmailVerification
            {
                Id = Guid.NewGuid(),
                Email = request.Email,
                Code = verificationCodeHash,
                ExpiresAt = DateTime.UtcNow.AddMinutes(15),
                IsUsed = false,
                CreatedAt = DateTime.UtcNow,
                UserId = existingUser?.Id
            };

            _context.EmailVerifications.Add(emailVerification);
            await _context.SaveChangesAsync();

            // Send verification email
            await _emailService.SendEmailVerificationCodeAsync(request.Email, verificationCode, expiryMinutes: 15);

            _logger.LogInformation($"Email verification code sent to {request.Email}");

            return Ok(new
            {
                message = "Verification code sent to your email",
                expiresIn = 900 // 15 minutes in seconds
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending email verification");
            return StatusCode(500, new { message = "Error sending verification code" });
        }
    }

    /// <summary>
    /// Verify email with code
    /// Completes email verification process
    /// </summary>
    [HttpPost("verify-email")]
    public async Task<IActionResult> VerifyEmail([FromBody] VerifyEmailRequest request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest(new { message = "Email and code are required" });

            // Find the verification record
            var emailVerification = await _context.EmailVerifications
                .FirstOrDefaultAsync(ev => 
                    ev.Email == request.Email && 
                    !ev.IsUsed && 
                    ev.ExpiresAt > DateTime.UtcNow);

            if (emailVerification == null)
                return BadRequest(new { message = "No active verification found for this email" });

            // Verify the code
            var isValidCode = VerifyCode(request.Code, emailVerification.Code);
            if (!isValidCode)
            {
                _logger.LogWarning($"Invalid email verification code for {request.Email}");
                return BadRequest(new { message = "Incorrect verification code" });
            }

            // Mark email as verified
            var user = emailVerification.UserId.HasValue 
                ? await _context.Users.FindAsync(emailVerification.UserId.Value)
                : await _context.Users.FirstOrDefaultAsync(u => u.Email == request.Email);

            if (user != null)
            {
                user.EmailVerified = true;
                user.EmailVerifiedAt = DateTime.UtcNow;
            }

            // Mark verification as used
            emailVerification.IsUsed = true;
            emailVerification.VerifiedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation($"Email verified for {request.Email}");

            return Ok(new
            {
                message = "Email verified successfully",
                verifiedAt = DateTime.UtcNow
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying email");
            return StatusCode(500, new { message = "Error verifying email" });
        }
    }

    // ==================== Helper Methods ====================

    /// <summary>
    /// Generate a secure random code (e.g., 6-digit number)
    /// </summary>
    private string GenerateSecureCode(int length = 6)
    {
        using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
        {
            var tokenData = new byte[length];
            rng.GetBytes(tokenData);
            
            if (length == 6)
            {
                // Generate 6-digit code (000000-999999)
                var code = Math.Abs(BitConverter.ToInt32(tokenData, 0)) % 1000000;
                return code.ToString("D6");
            }
            
            // Fallback: Base64
            return Convert.ToBase64String(tokenData).Substring(0, length).Replace("/", "0").Replace("+", "1");
        }
    }

    /// <summary>
    /// Hash a code using SHA256 for secure storage
    /// </summary>
    private string HashCode(string code)
    {
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
        {
            var hashedBytes = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(code));
            return Convert.ToBase64String(hashedBytes);
        }
    }

    /// <summary>
    /// Verify a code against its hash
    /// </summary>
    private bool VerifyCode(string code, string hash)
    {
        try
        {
            var codeHash = HashCode(code);
            return codeHash == hash;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// DTOs for logout and email verification
/// </summary>
public class LogoutSessionDto
{
    public Guid Id { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsVerified { get; set; }
}

public class VerifyLogoutRequest
{
    public Guid SessionId { get; set; }
    public string Code { get; set; } = string.Empty;
}

public class SendEmailVerificationRequest
{
    public string Email { get; set; } = string.Empty;
}

public class VerifyEmailRequest
{
    public string Email { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}
