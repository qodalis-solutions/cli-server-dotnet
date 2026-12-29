using Microsoft.AspNetCore.Mvc;

namespace Qodalis.Server.Controllers;

/// <summary>
/// Controller for API version discovery, reporting supported and preferred API versions.
/// </summary>
[ApiController]
[Route("api/qd")]
public class QdVersionController : ControllerBase
{
    /// <summary>
    /// Returns the supported API versions and the preferred version.
    /// </summary>
    [HttpGet("versions")]
    public IActionResult GetVersions()
    {
        return Ok(new
        {
            SupportedVersions = new[] { 1 },
            PreferredVersion = 1,
            ServerVersion = Qodalis.Server.Config.QdServerConfigProvider.ServerVersion,
            Streaming = true,
        });
    }
}
