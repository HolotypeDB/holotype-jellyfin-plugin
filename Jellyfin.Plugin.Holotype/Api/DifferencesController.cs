using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Holotype.Api;

/// <summary>
/// The movies and series Jellyfin identified differently from Holotype, for the
/// plugin's settings page, and the decisions about them. For administrators only.
/// </summary>
[ApiController]
[Route("Holotype/Differences")]
[Authorize(Policy = Policies.RequiresElevation)]
public class DifferencesController : ControllerBase
{
    private readonly DifferenceStore _store;
    private readonly MatchRefresher _refresher;
    private readonly ILibraryManager _libraryManager;

    public DifferencesController(DifferenceStore store, MatchRefresher refresher, ILibraryManager libraryManager)
    {
        _store = store;
        _refresher = refresher;
        _libraryManager = libraryManager;
    }

    /// <summary>Gets every difference kept: those to decide on first, the latest found first.</summary>
    /// <response code="200">The differences.</response>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<Difference>> List()
    {
        // Not to be kept by the browser: the list changes with every decision.
        Response.Headers.CacheControl = "no-store";
        return Ok(Listed(_store.List(), _libraryManager.GetItemById));
    }

    /// <summary>
    /// Puts Holotype's identity on the item, as Jellyfin's Identify does with
    /// TMDb's entry for Holotype's IMDb id, and queues its refresh.
    /// </summary>
    /// <param name="itemId">The movie or series.</param>
    /// <response code="204">The item has Holotype's ids and is queued for refreshing.</response>
    /// <response code="404">No difference is kept for the item, or the item is no longer in the library.</response>
    /// <response code="409">The item is locked in Jellyfin: left as it is, and no longer listed.</response>
    [HttpPost("{itemId}/Apply")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Apply([FromRoute] Guid itemId)
    {
        var difference = _store.Get(itemId);
        var item = difference is null ? null : _libraryManager.GetItemById(itemId);
        if (difference is null || item is null)
        {
            return NotFound();
        }

        var holotype = difference.Holotype;
        var tmdb = holotype.TmdbId is null ? null : new TmdbEntry { Id = holotype.TmdbId, Name = holotype.TmdbName, Year = holotype.TmdbYear };
        if (item.IsLocked
            || !await _refresher.IdentifyAsync(item, Identity.Choice(holotype.ImdbId, tmdb, holotype.Title, holotype.Year), byUser: true, HttpContext.RequestAborted).ConfigureAwait(false))
        {
            _store.Forget(itemId);
            return Conflict();
        }

        _store.Decide(itemId, DifferenceStatus.Applied);
        return NoContent();
    }

    /// <summary>Keeps the item as Jellyfin identified it; it is not raised again unless either side changes.</summary>
    /// <param name="itemId">The movie or series.</param>
    /// <response code="204">Recorded.</response>
    /// <response code="404">No difference is kept for the item.</response>
    [HttpPost("{itemId}/Keep")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Keep([FromRoute] Guid itemId)
        => _store.Decide(itemId, DifferenceStatus.Kept) ? NoContent() : NotFound();

    /// <summary>Puts a decided difference back on the list to decide on.</summary>
    /// <param name="itemId">The movie or series.</param>
    /// <response code="204">Recorded.</response>
    /// <response code="404">No difference is kept for the item.</response>
    [HttpPost("{itemId}/Reopen")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Reopen([FromRoute] Guid itemId)
        => _store.Decide(itemId, DifferenceStatus.Review) ? NoContent() : NotFound();

    /// <summary>The differences to show: not those of items locked in Jellyfin since they were found, which are left alone.</summary>
    internal static List<Difference> Listed(IEnumerable<Difference> differences, Func<Guid, BaseItem?> findById)
        => Ordered(differences.Where(d => findById(d.ItemId)?.IsLocked != true));

    internal static List<Difference> Ordered(IEnumerable<Difference> differences)
        => differences
            .OrderBy(d => d.Status switch { DifferenceStatus.Review => 0, DifferenceStatus.Kept => 1, _ => 2 })
            .ThenByDescending(d => d.Decided ?? d.Found)
            .ToList();
}
