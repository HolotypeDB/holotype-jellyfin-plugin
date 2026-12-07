using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Holotype.Api;

/// <summary>Serves the latest report of the task that identifies every file, to the plugin's settings page.</summary>
[ApiController]
[Route("Holotype")]
[Authorize(Policy = Policies.RequiresElevation)]
public class ReportController : ControllerBase
{
    private readonly ReportStore _reports;

    public ReportController(ReportStore reports)
    {
        _reports = reports;
    }

    /// <summary>Gets the latest report.</summary>
    /// <response code="200">The report.</response>
    /// <response code="404">The task has not run yet.</response>
    [HttpGet("Report")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult GetReport() =>
        System.IO.File.Exists(_reports.FilePath) ? PhysicalFile(_reports.FilePath, "application/json") : NotFound();
}
