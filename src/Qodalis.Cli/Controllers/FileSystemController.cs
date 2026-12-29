using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Plugin.FileSystem;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// Controller for filesystem operations (list, read, stat, download, upload, mkdir, delete).
/// Access is restricted to paths whitelisted via <see cref="FileSystem.FileSystemPathValidator"/>. Without
/// <c>AddFileSystem()</c> every route answers 404.
/// </summary>
[ApiController]
[Route("api/qcli/fs")]
public class FileSystemController : ControllerBase, IActionFilter
{
    private readonly IFileStorageProvider _provider;
    private readonly ILogger<FileSystemController> _logger;
    private readonly bool _enabled;

    /// <summary>
    /// Initializes a new instance of <see cref="FileSystemController"/>.
    /// </summary>
    /// <param name="provider">The file storage provider.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="options">The filesystem options, registered by <c>AddFileSystem()</c>; null when it is off.</param>
    public FileSystemController(IFileStorageProvider provider, ILogger<FileSystemController> logger,
        FileSystemOptions? options = null)
    {
        _provider = provider;
        _logger = logger;
        _enabled = options != null;
    }

    /// <summary>Answers 404 when the filesystem API is not enabled.</summary>
    [NonAction]
    public void OnActionExecuting(ActionExecutingContext context)
    {
        // No "error": the Console reads a 404 without one as "the filesystem plugin is not installed" (its Files page
        // then says so), as the Node and Python servers' missing route
        if (!_enabled)
            context.Result = NotFound(new { detail = "The filesystem API is not enabled", code = "FS_DISABLED" });
    }

    /// <inheritdoc />
    [NonAction]
    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    /// <summary>
    /// Lists entries in the specified directory.
    /// </summary>
    /// <param name="path">The directory path to list.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpGet("ls")]
    public async Task<IActionResult> ListDirectory([FromQuery] string path, CancellationToken ct)
    {
        _logger.LogDebug("Listing directory: {Path}", path);
        try
        {
            var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
            if (bad != null) return bad;
            var entries = await _provider.ListAsync(path, ct);
            // a text filter on the name applies with or without paging
            if (CliListPage.QueryOf(this).TryGetValue("q", out var q) && q.ToString().Length > 0) entries = [.. entries.Where(e => CliListPage.Matches(q, e.Name))];
            if (!paged) return Ok(new { Entries = entries });
            // directories first, then by name
            var ordered = entries.OrderBy(e => e.Type == "directory" ? 0 : 1).ThenBy(e => CliListPage.Key(e.Name), StringComparer.Ordinal).ToList();
            return Ok(CliListPage.Of(ordered, page, size));
        }
        catch (FileStorageNotFoundError ex)
        {
            return NotFound(new { Error = ex.Message });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (FileStorageNotADirectoryError ex)
        {
            return BadRequest(new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to list directory: {Path}: {Failure}", path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }

    /// <summary>
    /// Reads and returns the contents of a file.
    /// </summary>
    /// <param name="path">The file path to read.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpGet("cat")]
    public async Task<IActionResult> ReadFile([FromQuery] string path, CancellationToken ct)
    {
        _logger.LogDebug("Reading file: {Path}", path);
        try
        {
            var content = await _provider.ReadFileAsync(path, ct);
            return Ok(new { Content = content });
        }
        catch (FileStorageNotFoundError ex)
        {
            return NotFound(new { Error = ex.Message });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (FileStorageIsADirectoryError ex)
        {
            return BadRequest(new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to read file: {Path}: {Failure}", path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }

    /// <summary>
    /// Returns metadata (size, type, timestamps) for a file or directory.
    /// </summary>
    /// <param name="path">The path to inspect.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpGet("stat")]
    public async Task<IActionResult> GetFileInfo([FromQuery] string path, CancellationToken ct)
    {
        _logger.LogDebug("Getting file info: {Path}", path);
        try
        {
            var stat = await _provider.StatAsync(path, ct);
            return Ok(stat);
        }
        catch (FileStorageNotFoundError ex)
        {
            return NotFound(new { Error = ex.Message });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to get file info: {Path}: {Failure}", path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }

    /// <summary>
    /// Downloads a file as a binary stream.
    /// </summary>
    /// <param name="path">The file path to download.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpGet("download")]
    public async Task<IActionResult> DownloadFile([FromQuery] string path, CancellationToken ct)
    {
        _logger.LogDebug("Downloading file: {Path}", path);
        try
        {
            var stream = await _provider.GetDownloadStreamAsync(path, ct);
            var fileName = Path.GetFileName(path);
            return File(stream, "application/octet-stream", fileName);
        }
        catch (FileStorageNotFoundError ex)
        {
            return NotFound(new { Error = ex.Message });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (FileStorageIsADirectoryError ex)
        {
            return BadRequest(new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to download file: {Path}: {Failure}", path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }

    /// <summary>
    /// Uploads a file via multipart form data.
    /// </summary>
    /// <param name="file">The file to upload.</param>
    /// <param name="path">
    /// The file's full destination path, folder and file name (<c>/reports/rates.csv</c>); empty: the uploaded file's
    /// name at the root. A folder, or a path without a file name, is refused with 400.
    /// </param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpPost("upload")]
    public async Task<IActionResult> UploadFile(IFormFile file, [FromForm] string path, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new { Error = "No file provided." });
        }

        _logger.LogDebug("Uploading file: {Path}, size={Size}", path, file.Length);

        var filePath = string.IsNullOrEmpty(path) ? file.FileName : path;
        if (string.IsNullOrWhiteSpace(filePath.Trim('/', '\\')))
        {
            return BadRequest(new { Error = UploadPathHint(filePath) });
        }

        try
        {

            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            var content = ms.ToArray();

            await _provider.UploadFileAsync(filePath, content, ct);

            return Ok(new { Path = filePath, Size = file.Length });
        }
        catch (FileStorageIsADirectoryError)
        {
            return BadRequest(new { Error = UploadPathHint(filePath) });
        }
        catch (FileStorageNotADirectoryError ex)
        {
            return BadRequest(new { Error = ex.Message });
        }
        catch (FileStorageNotFoundError ex)
        {
            return NotFound(new { Error = ex.Message });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to upload file: {Path}: {Failure}", path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }

    /// <summary>Why an upload path was refused, with what to send instead.</summary>
    private static string UploadPathHint(string path) =>
        $"'{path}' is a folder: the upload path is the file's full path, folder and file name (e.g. /reports/rates.csv).";

    /// <summary>
    /// Creates a directory at the specified path.
    /// </summary>
    /// <param name="request">The request containing the directory path.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpPost("mkdir")]
    public async Task<IActionResult> CreateDirectory([FromBody] CreateDirectoryRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.Path))
        {
            return BadRequest(new { Error = "Path is required." });
        }

        _logger.LogDebug("Creating directory: {Path}", request.Path);

        try
        {
            var exists = await _provider.ExistsAsync(request.Path, ct);
            if (exists)
            {
                return Ok(new { Path = request.Path, Created = false, Message = "Directory already exists." });
            }

            await _provider.MkdirAsync(request.Path, recursive: true, ct);
            return Ok(new { Path = request.Path, Created = true });
        }
        catch (FileStorageExistsError)
        {
            return Ok(new { Path = request.Path, Created = false, Message = "Directory already exists." });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", request.Path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to create directory: {Path}: {Failure}", request.Path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }

    /// <summary>
    /// Deletes a file or directory recursively.
    /// </summary>
    /// <param name="path">The path to delete.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpDelete("rm")]
    public async Task<IActionResult> Delete([FromQuery] string path, CancellationToken ct)
    {
        _logger.LogDebug("Deleting: {Path}", path);
        try
        {
            var stat = await _provider.StatAsync(path, ct);
            await _provider.RemoveAsync(path, recursive: true, ct);
            return Ok(new { Path = path, Deleted = true, Type = stat.Type });
        }
        catch (FileStorageNotFoundError ex)
        {
            return NotFound(new { Error = ex.Message });
        }
        catch (FileStoragePermissionError ex)
        {
            _logger.LogWarning("Permission denied: {Path}", path);
            return StatusCode(403, new { Error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to delete: {Path}: {Failure}", path, CliLogSafe.Failure(ex));
            return StatusCode(500, new { Error = ex.Message });
        }
    }
}

/// <summary>
/// Request body for the create-directory endpoint.
/// </summary>
public class CreateDirectoryRequest
{
    /// <summary>Gets or sets the directory path to create.</summary>
    public string Path { get; set; } = string.Empty;
}
