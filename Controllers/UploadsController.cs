using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NCBA.DCL.Data;
using NCBA.DCL.Models;
using NCBA.DCL.DTOs;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace NCBA.DCL.Controllers;

[ApiController]
[Route("api/uploads")]
[Authorize]
public class UploadsController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<UploadsController> _logger;

    public UploadsController(ApplicationDbContext context, IWebHostEnvironment env, ILogger<UploadsController> logger)
    {
        _context = context;
        _env = env;
        _logger = logger;
    }

    [HttpGet]
    public IActionResult Test() => Ok(new { message = "Upload API is working!" });

    // Handle legacy /uploads/{id}/{filename} pattern
    [HttpGet("~/uploads/{id}/{**filename}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetFileByIdLegacy(Guid id, string filename)
    {
        try
        {
            _logger.LogInformation($"GetFileByIdLegacy called with ID: {id}, filename: {filename}");
            
            // First try to find in Uploads table (binary storage)
            var upload = await _context.Uploads.FindAsync(id);
            if (upload != null && upload.FileData != null && upload.FileData.Length > 0)
            {
                _logger.LogInformation($"Found in Uploads table. Serving file {upload.FileName} via legacy route ({upload.FileData.Length} bytes)");
                return File(upload.FileData, upload.FileType ?? "application/octet-stream", upload.FileName);
            }

            // If not found in Uploads, try SupportingDocs table (file system storage)
            _logger.LogInformation($"Not found in Uploads table, checking SupportingDocs...");
            var connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT FileName, FileUrl, FileSize, FileType FROM SupportingDocs WHERE Id = @id LIMIT 1";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = id;
                cmd.Parameters.Add(idParam);
                
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var supportingDocFileName = reader.GetString(0);
                        var supportingDocFileUrl = reader.GetString(1);
                        var supportingDocFileSize = reader.GetInt64(2);
                        var supportingDocFileType = reader.IsDBNull(3) ? "application/octet-stream" : reader.GetString(3);
                        
                        _logger.LogInformation($"Found in SupportingDocs table: {supportingDocFileName}, FileUrl: {supportingDocFileUrl}");
                        
                        await connection.CloseAsync();
                        
                        // Try to read file from disk
                        if (!string.IsNullOrEmpty(supportingDocFileUrl))
                        {
                            string filePath = ResolveFilePath(supportingDocFileUrl);
                            
                            _logger.LogInformation($"Attempting to read file from disk: {filePath}");
                            
                            if (System.IO.File.Exists(filePath))
                            {
                                var fileBytes = await System.IO.File.ReadAllBytesAsync(filePath);
                                _logger.LogInformation($"Successfully read file from disk ({fileBytes.Length} bytes). Serving via legacy route.");
                                return File(fileBytes, supportingDocFileType, supportingDocFileName);
                            }
                            else
                            {
                                _logger.LogWarning($"File not found on disk at path: {filePath}");
                            }
                        }
                        else
                        {
                            _logger.LogWarning($"SupportingDoc record found but FileUrl is empty");
                        }
                    }
                }
            }
            await connection.CloseAsync();
            
            // Check if ID is a Checklist ID and try to get supporting docs for that checklist
            _logger.LogInformation($"ID not found as file, checking if it's a Checklist ID...");
            connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, FileName, FileUrl, FileSize, FileType FROM SupportingDocs WHERE ChecklistId = @checklistId ORDER BY UploadedAt DESC LIMIT 1";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@checklistId";
                idParam.Value = id;
                cmd.Parameters.Add(idParam);
                
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var fileId = reader.GetGuid(0);
                        var supportingDocFileName = reader.GetString(1);
                        var supportingDocFileUrl = reader.GetString(2);
                        var supportingDocFileSize = reader.GetInt64(3);
                        var supportingDocFileType = reader.IsDBNull(4) ? "application/octet-stream" : reader.GetString(4);
                        
                        _logger.LogInformation($"Found supporting doc for checklist {id}: {supportingDocFileName} (File ID: {fileId})");
                        
                        await connection.CloseAsync();
                        
                        // Try to read file from disk
                        if (!string.IsNullOrEmpty(supportingDocFileUrl))
                        {
                            string filePath = ResolveFilePath(supportingDocFileUrl);
                            
                            _logger.LogInformation($"Attempting to read file from disk: {filePath}");
                            
                            if (System.IO.File.Exists(filePath))
                            {
                                var fileBytes = await System.IO.File.ReadAllBytesAsync(filePath);
                                _logger.LogInformation($"Successfully read file from disk ({fileBytes.Length} bytes). Serving via legacy route.");
                                return File(fileBytes, supportingDocFileType, supportingDocFileName);
                            }
                            else
                            {
                                _logger.LogWarning($"File not found on disk at path: {filePath}");
                                return NotFound(new { success = false, error = "File not found on disk", path = filePath, fileId = fileId });
                            }
                        }
                        else
                        {
                            _logger.LogWarning($"SupportingDoc record found but FileUrl is empty");
                            return NotFound(new { success = false, error = "FileUrl is empty", fileId = fileId });
                        }
                    }
                }
            }
            await connection.CloseAsync();
            
            _logger.LogWarning($"File with ID {id} not found in either Uploads or SupportingDocs tables");
            return NotFound(new { success = false, error = "File not found" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get file by ID (legacy) error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    [HttpPost]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> Upload([FromForm] NCBA.DCL.DTOs.FileUploadDto dto)
    {
        try
        {
            if (dto.File == null || dto.File.Length == 0)
                return BadRequest(new { success = false, error = "No file uploaded" });

            _logger.LogInformation($"Upload started: fileName={dto.File.FileName}, fileSize={dto.File.Length}, contentType={dto.File.ContentType}");

            var checklistIdStr = dto.ChecklistId;
            var documentIdStr = dto.DocumentId;
            var documentName = dto.DocumentName ?? dto.File.FileName;
            var category = dto.Category;

            // Read file as binary
            byte[] fileData;
            using (var stream = new MemoryStream())
            {
                await dto.File.CopyToAsync(stream);
                fileData = stream.ToArray();
            }

            _logger.LogInformation($"File read to memory: {fileData.Length} bytes");

            var upload = new Upload
            {
                Id = Guid.NewGuid(),
                ChecklistId = Guid.TryParse(checklistIdStr, out var cId) ? cId : (Guid?)null,
                DocumentId = Guid.TryParse(documentIdStr, out var dId) ? dId : (Guid?)null,
                DocumentName = documentName,
                Category = category,
                FileName = dto.File.FileName,
                FileData = fileData, // Store binary data in database
                FilePath = null, // No longer using filesystem
                FileUrl = null, // Will be set after saving
                FileSize = dto.File.Length,
                FileType = dto.File.ContentType,
                UploadedBy = User?.Identity?.Name ?? "RM",
                Status = "active",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _logger.LogInformation($"Upload object created with ID: {upload.Id}, FileData length: {upload.FileData?.Length ?? 0}");

            _context.Uploads.Add(upload);
            int rowsAffected = await _context.SaveChangesAsync();
            _logger.LogInformation($"Upload SaveChangesAsync returned: {rowsAffected} rows affected");

            _logger.LogInformation($"Upload saved to database. Upload ID: {upload.Id}");

            // VERIFY using raw SQL (bypasses EF Core cache to ensure DB actually has it)
            var connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM Uploads WHERE Id = @id";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = upload.Id;
                cmd.Parameters.Add(idParam);
                
                var count = (long?)await cmd.ExecuteScalarAsync() ?? 0;
                _logger.LogInformation($"SQL verification: {count} record(s) found with ID {upload.Id}");
                
                if (count == 0)
                {
                    _logger.LogError($"CRITICAL: Upload record with ID {upload.Id} NOT found in database after SaveChangesAsync!");
                    return StatusCode(500, new { success = false, error = "Upload record not persisted to database" });
                }
            }
            await connection.CloseAsync();
            
            _logger.LogInformation($"VERIFIED: Upload record exists in database");

            // Set the fileUrl with the actual upload ID
            upload.FileUrl = $"/api/uploads/{upload.Id}";
            _context.Uploads.Update(upload);
            await _context.SaveChangesAsync();

            _logger.LogInformation($"FileUrl updated: {upload.FileUrl}");

            return StatusCode(201, new
            {
                success = true,
                data = new
                {
                    _id = upload.Id,
                    checklistId = upload.ChecklistId,
                    documentId = upload.DocumentId,
                    documentName = upload.DocumentName,
                    category = upload.Category,
                    fileName = upload.FileName,
                    fileUrl = upload.FileUrl,
                    fileSize = upload.FileSize,
                    fileType = upload.FileType,
                    uploadedBy = upload.UploadedBy,
                    status = upload.Status,
                    createdAt = upload.CreatedAt,
                    updatedAt = upload.UpdatedAt
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Upload error");
            return StatusCode(500, new { success = false, error = ex.Message, innerError = ex.InnerException?.Message });
        }
    }

    [HttpGet("{id}")]
    [AllowAnonymous]
    public async Task<IActionResult> GetById(Guid id)
    {
        try
        {
            _logger.LogInformation($"GetById called with ID: {id}");
            
            // First try Uploads table (binary storage)
            var upload = await _context.Uploads.FindAsync(id);
            if (upload != null && upload.FileData != null && upload.FileData.Length > 0)
            {
                _logger.LogInformation($"Found in Uploads table. Serving file {upload.FileName} ({upload.FileData.Length} bytes)");
                return File(upload.FileData, upload.FileType ?? "application/octet-stream", upload.FileName);
            }

            // If not found in Uploads, try SupportingDocs table (file system storage)
            _logger.LogInformation($"Not found in Uploads table, checking SupportingDocs...");
            var connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT FileName, FileUrl, FileSize, FileType FROM SupportingDocs WHERE Id = @id LIMIT 1";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = id;
                cmd.Parameters.Add(idParam);
                
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var supportingDocFileName = reader.GetString(0);
                        var supportingDocFileUrl = reader.GetString(1);
                        var supportingDocFileSize = reader.GetInt64(2);
                        var supportingDocFileType = reader.IsDBNull(3) ? "application/octet-stream" : reader.GetString(3);
                        
                        _logger.LogInformation($"Found in SupportingDocs table: {supportingDocFileName}, FileUrl: {supportingDocFileUrl}");
                        
                        await connection.CloseAsync();
                        
                        // Try to read file from disk
                        if (!string.IsNullOrEmpty(supportingDocFileUrl))
                        {
                            string filePath = ResolveFilePath(supportingDocFileUrl);
                            
                            _logger.LogInformation($"Attempting to read file from disk: {filePath}");
                            
                            if (System.IO.File.Exists(filePath))
                            {
                                var fileBytes = await System.IO.File.ReadAllBytesAsync(filePath);
                                _logger.LogInformation($"Successfully read file from disk ({fileBytes.Length} bytes). Serving.");
                                return File(fileBytes, supportingDocFileType, supportingDocFileName);
                            }
                            else
                            {
                                _logger.LogWarning($"File not found on disk at path: {filePath}");
                                return NotFound(new { success = false, error = "File not found on disk", path = filePath });
                            }
                        }
                        else
                        {
                            _logger.LogWarning($"SupportingDoc record found but FileUrl is empty");
                            return NotFound(new { success = false, error = "FileUrl is empty" });
                        }
                    }
                }
            }
            await connection.CloseAsync();
            
            // Check if ID is a Checklist ID and try to get supporting docs for that checklist
            _logger.LogInformation($"ID not found as file, checking if it's a Checklist ID...");
            connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, FileName, FileUrl, FileSize, FileType FROM SupportingDocs WHERE ChecklistId = @checklistId ORDER BY UploadedAt DESC LIMIT 1";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@checklistId";
                idParam.Value = id;
                cmd.Parameters.Add(idParam);
                
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        var fileId = reader.GetGuid(0);
                        var supportingDocFileName = reader.GetString(1);
                        var supportingDocFileUrl = reader.GetString(2);
                        var supportingDocFileSize = reader.GetInt64(3);
                        var supportingDocFileType = reader.IsDBNull(4) ? "application/octet-stream" : reader.GetString(4);
                        
                        _logger.LogInformation($"Found supporting doc for checklist {id}: {supportingDocFileName} (File ID: {fileId})");
                        
                        await connection.CloseAsync();
                        
                        // Try to read file from disk
                        if (!string.IsNullOrEmpty(supportingDocFileUrl))
                        {
                            string filePath = ResolveFilePath(supportingDocFileUrl);
                            
                            _logger.LogInformation($"Attempting to read file from disk: {filePath}");
                            
                            if (System.IO.File.Exists(filePath))
                            {
                                var fileBytes = await System.IO.File.ReadAllBytesAsync(filePath);
                                _logger.LogInformation($"Successfully read file from disk ({fileBytes.Length} bytes). Serving.");
                                return File(fileBytes, supportingDocFileType, supportingDocFileName);
                            }
                            else
                            {
                                _logger.LogWarning($"File not found on disk at path: {filePath}");
                                return NotFound(new { success = false, error = "File not found on disk", path = filePath, fileId = fileId });
                            }
                        }
                        else
                        {
                            _logger.LogWarning($"SupportingDoc record found but FileUrl is empty");
                            return NotFound(new { success = false, error = "FileUrl is empty", fileId = fileId });
                        }
                    }
                }
            }
            await connection.CloseAsync();
            
            _logger.LogWarning($"File with ID {id} not found in either Uploads or SupportingDocs tables");
            return NotFound(new { success = false, error = "File not found", requestedId = id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get file error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    // Debug endpoint to list all uploads
    [HttpGet("debug/list")]
    [AllowAnonymous]
    public async Task<IActionResult> ListAllUploads()
    {
        try
        {
            var uploads = await _context.Uploads
                .Select(u => new
                {
                    id = u.Id,
                    fileName = u.FileName,
                    fileSize = u.FileData != null ? u.FileData.Length : 0,
                    category = u.Category,
                    checklistId = u.ChecklistId,
                    createdAt = u.CreatedAt
                })
                .ToListAsync();

            return Ok(new { success = true, count = uploads.Count, data = uploads });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "List all uploads error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    [HttpGet("checklist/{checklistId}")]
    public async Task<IActionResult> GetByChecklist(Guid checklistId)
    {
        var uploads = await _context.Uploads
            .Where(u => u.ChecklistId == checklistId && u.Status == "active")
            .ToListAsync();

        return Ok(new { success = true, data = uploads });
    }

    [HttpDelete("{id}")]
    [Authorize]
    public async Task<IActionResult> Delete(Guid id)
    {
        try
        {
            _logger.LogInformation($"Delete called for ID: {id}");

            // First check if it's in the Uploads table
            var upload = await _context.Uploads.FindAsync(id);
            if (upload != null)
            {
                _logger.LogInformation($"Found upload in Uploads table: {upload.FileName}");
                // Get current user for authorization
                var userIdClaim = User?.FindFirst("id")?.Value ?? User?.FindFirst("sub")?.Value;
                Guid.TryParse(userIdClaim, out var userId);
                var user = userId != Guid.Empty ? await _context.Users.FindAsync(userId) : null;

                // If it's a supporting doc, redirect to the supporting-docs delete endpoint (that enforces ownership)
                if (upload.Category == "supporting_doc")
                {
                    _logger.LogInformation($"Upload is a supporting doc, using supporting doc deletion handler");
                    return await DeleteSupportingDoc(id);
                }

                // For regular uploads, enforce that only the uploader or an admin can delete
                var currentUserName = User?.Identity?.Name ?? "";
                var currentUserRole = user?.Role.ToString() ?? "";
                if (upload.UploadedBy != currentUserName && currentUserRole != UserRole.Admin.ToString())
                {
                    _logger.LogWarning($"User {currentUserName} not authorized to delete upload {id}");
                    return Forbid();
                }

                // For regular uploads, delete from disk and database
                if (!string.IsNullOrEmpty(upload.FilePath))
                {
                    var fullPath = Path.Combine(_env.ContentRootPath, upload.FilePath.TrimStart('/', '\\'));
                    if (System.IO.File.Exists(fullPath))
                    {
                        System.IO.File.Delete(fullPath);
                        _logger.LogInformation($"Deleted file from disk: {fullPath}");
                    }
                }

                _context.Uploads.Remove(upload);
                await _context.SaveChangesAsync();
                _logger.LogInformation($"Deleted upload record: {upload.FileName}");

                return Ok(new { success = true, message = "File deleted successfully", data = new { id = upload.Id, fileName = upload.FileName } });
            }

            // If not in Uploads table, check SupportingDocs (for old format)
            _logger.LogInformation($"Not found in Uploads, checking SupportingDocs...");
            return await DeleteSupportingDoc(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    // Supporting Documents Endpoints
    [HttpPost("supporting-docs")]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> UploadSupportingDoc([FromForm] SupportingDocUploadDto dto)
    {
        try
        {
            if (dto.File == null || dto.File.Length == 0)
                return BadRequest(new { success = false, error = "No file uploaded" });

            if (!Guid.TryParse(dto.ChecklistId, out var checklistId))
                return BadRequest(new { success = false, error = "Invalid checklist ID" });

            _logger.LogInformation($"UploadSupportingDoc started: fileName={dto.File.FileName}, fileSize={dto.File.Length}, checklistId={checklistId}");

            // Read file as binary
            byte[] fileData;
            using (var stream = new MemoryStream())
            {
                await dto.File.CopyToAsync(stream);
                fileData = stream.ToArray();
            }

            _logger.LogInformation($"Supporting doc file read to memory: {fileData.Length} bytes");

            var upload = new Upload
            {
                Id = Guid.NewGuid(),
                ChecklistId = checklistId,
                DocumentName = "supporting_doc",
                Category = "supporting_doc",
                FileName = dto.File.FileName,
                FileData = fileData,
                FilePath = null,
                FileUrl = null,
                FileSize = dto.File.Length,
                FileType = dto.File.ContentType,
                UploadedBy = User?.Identity?.Name ?? "RM",
                Status = "active",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            _logger.LogInformation($"Supporting doc upload object created with ID: {upload.Id}, FileData length: {upload.FileData?.Length ?? 0}");

            _context.Uploads.Add(upload);
            int rowsAffected = await _context.SaveChangesAsync();
            _logger.LogInformation($"Supporting doc SaveChangesAsync returned: {rowsAffected} rows affected");

            _logger.LogInformation($"Supporting doc saved to database. Upload ID: {upload.Id}");

            // VERIFY using raw SQL (bypasses EF Core cache to ensure DB actually has it)
            var connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM Uploads WHERE Id = @id";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = upload.Id;
                cmd.Parameters.Add(idParam);
                
                var count = (long?)await cmd.ExecuteScalarAsync() ?? 0;
                _logger.LogInformation($"SQL verification for supporting doc: {count} record(s) found with ID {upload.Id}");
                
                if (count == 0)
                {
                    _logger.LogError($"CRITICAL: Supporting doc record with ID {upload.Id} NOT found in database after SaveChangesAsync!");
                    return StatusCode(500, new { success = false, error = "Supporting doc record not persisted to database" });
                }
            }
            await connection.CloseAsync();
            
            _logger.LogInformation($"VERIFIED: Supporting doc record exists in database");

            // Set the fileUrl with the actual upload ID
            upload.FileUrl = $"/api/uploads/{upload.Id}";
            _context.Uploads.Update(upload);
            await _context.SaveChangesAsync();

            _logger.LogInformation($"Supporting doc FileUrl updated: {upload.FileUrl}");

            return StatusCode(201, new
            {
                success = true,
                data = new
                {
                    _id = upload.Id,
                    checklistId = upload.ChecklistId,
                    documentName = upload.DocumentName,
                    category = upload.Category,
                    fileName = upload.FileName,
                    fileUrl = upload.FileUrl,
                    fileSize = upload.FileSize,
                    fileType = upload.FileType,
                    uploadedBy = upload.UploadedBy,
                    status = upload.Status,
                    createdAt = upload.CreatedAt,
                    updatedAt = upload.UpdatedAt
                }
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Supporting doc upload error");
            return StatusCode(500, new { success = false, error = ex.Message, innerError = ex.InnerException?.Message });
        }
    }

    [HttpGet("supporting-docs/{id}/download")]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadSupportingDoc(Guid id)
    {
        try
        {
            var upload = await _context.Uploads
                .FirstOrDefaultAsync(u => u.Id == id && u.Category == "supporting_doc");
            
            if (upload == null)
                return NotFound(new { success = false, error = "Supporting document not found" });

            if (upload.FileData == null || upload.FileData.Length == 0)
                return NotFound(new { success = false, error = "File data not found" });

            // Return file as binary with appropriate content type
            return File(upload.FileData, upload.FileType ?? "application/octet-stream", upload.FileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Download supporting doc error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    [HttpGet("supporting-docs/checklist/{checklistId}")]
    [HttpGet("supporting-docs/{checklistId}")]
    [Authorize]
    public async Task<IActionResult> GetSupportingDocsByChecklist(Guid checklistId)
    {
        try
        {
            // Get current user info for permission checking
            var userIdClaim = User?.FindFirst("id")?.Value ?? User?.FindFirst("sub")?.Value;
            var currentUserName = User?.Identity?.Name ?? "";
            var currentUserRole = User?.FindFirst(ClaimTypes.Role)?.Value ?? "";

            _logger.LogInformation($"GetSupportingDocsByChecklist called. Current user: {currentUserName}, Role: {currentUserRole}");

            // If the current user is an RM, only show supporting docs they uploaded (so creator uploads don't show under RM comment trail)
            IQueryable<Upload> query = _context.Uploads
                .Where(u => u.ChecklistId == checklistId && u.Category == "supporting_doc" && u.Status == "active");

            if (currentUserRole == UserRole.RM.ToString())
            {
                query = query.Where(u => u.UploadedBy == currentUserName);
            }

            var uploads = await query
                .OrderByDescending(u => u.CreatedAt)
                .Select(u => new
                {
                    _id = u.Id,
                    checklistId = u.ChecklistId,
                    fileName = u.FileName,
                    fileUrl = u.FileUrl,
                    fileSize = u.FileSize,
                    fileType = u.FileType,
                    uploadedBy = u.UploadedBy,
                    uploadedAt = u.CreatedAt,
                    // User can delete if they uploaded it OR if they're an admin
                    canDelete = (u.UploadedBy == currentUserName || currentUserRole == "Admin")
                })
                .ToListAsync();

            _logger.LogInformation($"Returning {uploads.Count} supporting documents for checklist {checklistId}");

            return Ok(new { success = true, data = uploads });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get supporting docs by checklist error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    [HttpDelete("supporting-docs/{id}")]
    [Authorize]
    public async Task<IActionResult> DeleteSupportingDoc(Guid id)
    {
        try
        {
            _logger.LogInformation($"DeleteSupportingDoc called for ID: {id}");

            // Get current user
            var userIdClaim = User?.FindFirst("id")?.Value ?? User?.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var userId))
                return Unauthorized(new { success = false, error = "User not identified" });

            var user = await _context.Users.FindAsync(userId);
            if (user == null)
                return Unauthorized(new { success = false, error = "User not found" });

            // First check in Uploads table
            var upload = await _context.Uploads.FindAsync(id);
            if (upload != null && upload.Category == "supporting_doc")
            {
                _logger.LogInformation($"Found supporting doc in Uploads table: {upload.FileName}");
                
                // Check if user is the uploader or is an admin
                if (upload.UploadedBy != User?.Identity?.Name && user.Role != UserRole.Admin)
                {
                    _logger.LogWarning($"User {user.Name} not authorized to delete upload {id}");
                    return Forbid();
                }

                // Log the deletion
                var log = new ChecklistLog
                {
                    Id = Guid.NewGuid(),
                    ChecklistId = upload.ChecklistId ?? Guid.Empty,
                    UserId = userId,
                    User = user,
                    Message = $"{user.Name} ({user.Role}) deleted supporting document: {upload.FileName}",
                    Timestamp = DateTime.UtcNow
                };
                _context.ChecklistLogs.Add(log);

                _context.Uploads.Remove(upload);
                await _context.SaveChangesAsync();
                _logger.LogInformation($"Deleted supporting doc from Uploads table: {upload.FileName}");

                return Ok(new { success = true, message = "Supporting document deleted successfully", data = new { id = upload.Id, fileName = upload.FileName } });
            }

            // If not in Uploads table, check in SupportingDocs table (original storage)
            _logger.LogInformation($"Not found in Uploads table, checking SupportingDocs table...");
            var connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            
            SupportingDoc? supportingDoc = null;
            string? fileUrl = null;
            string? fileName = null;

            using (var cmd = connection.CreateCommand())
            {
                // Include ChecklistId so we can log deletions against the correct checklist
                cmd.CommandText = "SELECT Id, FileName, FileUrl, UploadedById, UploadedByRole, ChecklistId FROM SupportingDocs WHERE Id = @id LIMIT 1";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = id;
                cmd.Parameters.Add(idParam);
                
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        supportingDoc = new SupportingDoc
                        {
                            Id = reader.GetGuid(0),
                            FileName = reader.GetString(1),
                            FileUrl = reader.GetString(2),
                            UploadedByRole = reader.IsDBNull(4) ? null : reader.GetString(4),
                            ChecklistId = reader.IsDBNull(5) ? Guid.Empty : reader.GetGuid(5)
                        };

                        if (!reader.IsDBNull(3))
                        {
                            supportingDoc.UploadedById = reader.GetGuid(3);
                        }

                        fileUrl = supportingDoc.FileUrl;
                        fileName = supportingDoc.FileName;
                    }
                }
            }
            await connection.CloseAsync();

            if (supportingDoc == null)
            {
                _logger.LogWarning($"Supporting doc with ID {id} not found in either Uploads or SupportingDocs tables");
                return NotFound(new { success = false, error = "Supporting document not found" });
            }

            _logger.LogInformation($"Found supporting doc in SupportingDocs table: {fileName}");

            // Check if user is authorized
            if (supportingDoc.UploadedById != userId && user.Role != UserRole.Admin)
            {
                _logger.LogWarning($"User {user.Name} not authorized to delete SupportingDoc {id}");
                return Forbid();
            }

            // Delete file from disk
            if (!string.IsNullOrEmpty(fileUrl))
            {
                string filePath = ResolveFilePath(fileUrl);
                if (System.IO.File.Exists(filePath))
                {
                    try
                    {
                        System.IO.File.Delete(filePath);
                        _logger.LogInformation($"Deleted file from disk: {filePath}");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, $"Failed to delete file from disk: {filePath}");
                    }
                }
                else
                {
                    _logger.LogWarning($"File not found on disk: {filePath}");
                }
            }

            // Delete from database
            connection = _context.Database.GetDbConnection();
            await connection.OpenAsync();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM SupportingDocs WHERE Id = @id";
                var idParam = cmd.CreateParameter();
                idParam.ParameterName = "@id";
                idParam.Value = id;
                cmd.Parameters.Add(idParam);
                
                var rowsDeleted = await cmd.ExecuteNonQueryAsync();
                _logger.LogInformation($"Deleted {rowsDeleted} rows from SupportingDocs table");
            }
            await connection.CloseAsync();

            // Log the deletion
            var deleteLog = new ChecklistLog
            {
                Id = Guid.NewGuid(),
                ChecklistId = supportingDoc.ChecklistId,
                UserId = userId,
                User = user,
                Message = $"{user.Name} ({user.Role}) deleted supporting document: {fileName}",
                Timestamp = DateTime.UtcNow
            };
            _context.ChecklistLogs.Add(deleteLog);
            await _context.SaveChangesAsync();
            _logger.LogInformation($"Logged deletion for supporting doc: {fileName}");

            return Ok(new { success = true, message = "Supporting document deleted successfully", data = new { id = supportingDoc.Id, fileName = fileName } });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Delete supporting doc error: {ex.Message}\n{ex.StackTrace}");
            return StatusCode(500, new { success = false, error = ex.Message, stackTrace = ex.StackTrace });
        }
    }

    [HttpGet("supporting-docs/my-uploads/{checklistId}")]
    [Authorize]
    public async Task<IActionResult> GetMyUploadedSupportingDocs(Guid checklistId)
    {
        try
        {
            // Get current user
            var userIdClaim = User?.FindFirst("id")?.Value ?? User?.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var userId))
                return Unauthorized(new { success = false, error = "User not identified" });

            var currentUserName = User?.Identity?.Name ?? "";

            // Get supporting documents uploaded by current user for this checklist
            var myUploadedDocs = await _context.Uploads
                .Where(u => u.ChecklistId == checklistId && u.Category == "supporting_doc" && u.UploadedBy == currentUserName && u.Status == "active")
                .OrderByDescending(u => u.CreatedAt)
                .Select(u => new
                {
                    _id = u.Id,
                    checklistId = u.ChecklistId,
                    fileName = u.FileName,
                    fileUrl = u.FileUrl,
                    fileSize = u.FileSize,
                    fileType = u.FileType,
                    uploadedBy = u.UploadedBy,
                    uploadedAt = u.CreatedAt,
                    canDelete = true
                })
                .ToListAsync();

            return Ok(new { success = true, data = myUploadedDocs, count = myUploadedDocs.Count });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get my supporting docs error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    [HttpGet("supporting-docs/all-my-uploads")]
    [Authorize]
    public async Task<IActionResult> GetAllMyUploadedSupportingDocs()
    {
        try
        {
            // Get current user
            var userIdClaim = User?.FindFirst("id")?.Value ?? User?.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var userId))
                return Unauthorized(new { success = false, error = "User not identified" });

            var currentUserName = User?.Identity?.Name ?? "";

            // Get all supporting documents uploaded by current user
            var myUploadedDocs = await _context.Uploads
                .Where(u => u.Category == "supporting_doc" && u.UploadedBy == currentUserName && u.Status == "active")
                .OrderByDescending(u => u.CreatedAt)
                .Select(u => new
                {
                    _id = u.Id,
                    checklistId = u.ChecklistId,
                    fileName = u.FileName,
                    fileUrl = u.FileUrl,
                    fileSize = u.FileSize,
                    fileType = u.FileType,
                    uploadedAt = u.CreatedAt,
                    canDelete = true
                })
                .ToListAsync();

            return Ok(new { success = true, data = myUploadedDocs, count = myUploadedDocs.Count });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get all my supporting docs error");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    /// <summary>
    /// Helper method to resolve file paths, handling both absolute and relative paths with proper formatting.
    /// Files are stored in two possible locations:
    /// - {project_root}/uploads/ - for supporting documents (traditional location)
    /// - {webroot}/uploads/ - for other uploads (wwwroot location)
    /// </summary>
    private string ResolveFilePath(string fileUrl)
    {
        if (string.IsNullOrEmpty(fileUrl))
            return fileUrl;

        // Remove leading slashes to normalize the path
        string normalizedPath = fileUrl.TrimStart('/').TrimStart('\\');
        
        // If the path is already rooted (absolute on Windows or Unix), use it as-is
        if (Path.IsPathRooted(normalizedPath))
        {
            _logger.LogInformation($"Path is already absolute: {normalizedPath}");
            return normalizedPath;
        }
        
        // Check if path starts with 'uploads' - these are stored in project root, not wwwroot
        if (normalizedPath.StartsWith("uploads", StringComparison.OrdinalIgnoreCase))
        {
            // Resolve relative to project content root
            string contentRoot = _env.ContentRootPath ?? Directory.GetCurrentDirectory();
            string resolvedPath = Path.Combine(contentRoot, normalizedPath);
            resolvedPath = Path.GetFullPath(resolvedPath);
            _logger.LogInformation($"ResolveFilePath (project root): '{fileUrl}' -> '{resolvedPath}'");
            return resolvedPath;
        }
        
        // Otherwise, combine with WebRootPath
        string webRoot = _env.WebRootPath ?? "wwwroot";
        string webResolvedPath = Path.Combine(webRoot, normalizedPath);
        webResolvedPath = Path.GetFullPath(webResolvedPath);
        _logger.LogInformation($"ResolveFilePath (wwwroot): '{fileUrl}' -> '{webResolvedPath}'");
        return webResolvedPath;
    }
}
