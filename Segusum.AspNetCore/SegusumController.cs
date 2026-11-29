using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using System.Net;
using Seg;

namespace Segusum.AspNetCore;

/// <summary>
/// Controller HTTP condiviso del motore. Un gioco fornisce soltanto la
/// factory dei propri World tramite AddSegusum in Program.cs.
/// </summary>
public sealed class SegusumController : ApiBase
{
    private readonly ISegusumWorldFactory worldFactory;

    public SegusumController(ISegusumWorldFactory worldFactory, SegusumSessionStore sessionStore)
        : base(sessionStore)
    {
        this.worldFactory = worldFactory;
    }

    public override WorldBase buildEmptyWorld(string lang)
        => worldFactory.Create(lang, tutorialMode: false);

    protected override WorldBase buildEmptyWorld(string lang, bool tutorialMode)
        => worldFactory.Create(lang, tutorialMode);

    [HttpPost, HttpGet]
    [Route("api/test")]
    public IActionResult test() => Ok("ok");

    [HttpPost]
    [Route("api/logout")]
    public IActionResult logout()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            sessionStore.Remove(authorization.Substring("Bearer ".Length).Trim());
        return Ok(new ApiReturnVal { ret = "ok" });
    }

    [HttpGet]
    [Route("api/last")]
    public IActionResult last() => checkLastUsersImpl();

    [HttpPost]
    [Route("api/createUserAndStartGame")]
    public IActionResult createUserAndStartGame([FromBody] InputCreateUserAndStartGame2 i)
        => createUserAndStartGameImpl(i);

    [HttpPost]
    [Route("api/startNewGame")]
    public IActionResult startNewGame([FromBody] Credentials i)
        => startNewGameImpl(i);

    [HttpPost]
    [Route("api/setGameMode")]
    public IActionResult setGameMode([FromBody] GameModeInput i)
        => setGameModeImpl(i);

    [HttpPost]
    [Route("api/saveGameWithName")]
    public IActionResult saveGameWithName([FromBody] SaveGameWithNameInput i)
        => saveGameWithNameImpl(i);

    [HttpPost]
    [Route("api/loadGameWithName")]
    public IActionResult loadGameWithName([FromBody] SaveGameWithNameInput i)
        => loadGameWithNameImpl(i);

    [HttpPost]
    [Route("api/cancelTextInputAction")]
    public IActionResult cancelTextInputAction([FromBody] CancelTextInputInput i)
        => cancelTextInputImpl(i);

    [HttpPost]
    [Route("api/submitTextInputAction")]
    public IActionResult submitTextInputAction([FromBody] SubmitTextInputInput i)
        => submitTextInputImpl(i);

    [HttpPost]
    [Route("api/talkHere")]
    public IActionResult talkHere([FromBody] Credentials i)
        => talkHereImpl(i);

    [HttpPost]
    [Route("api/quickMove")]
    public IActionResult quickMove([FromBody] QuickMoveInput i)
        => quickMoveImpl(i);

    [HttpPost]
    [Route("api/useWith")]
    public IActionResult usewith([FromBody] UseWithActionInput i)
        => useWithImpl(i);

    [HttpPost]
    [Route("api/useFor")]
    public IActionResult useFor([FromBody] UseForInput i)
        => useForImpl(i);

    [HttpPost]
    [Route("api/tutorialPrompt")]
    public IActionResult tutorialPrompt([FromBody] TutorialPromptInput i)
        => tutorialPromptImpl(i);

    [HttpPost]
    [Route("api/isActually")]
    public IActionResult isActually([FromBody] IsActuallyInput i)
        => isActuallyImpl(i);

    [HttpPost]
    [Route("api/useHere")]
    public IActionResult useHere([FromBody] LookPickupRememberInput i)
        => lookPickupImpl(i, ispickup: false, isUseHere: true, isLook: false, isRemember: false);

    [HttpPost]
    [Route("api/useInComposer")]
    public IActionResult useWithComposerAction([FromBody] UseInComposerInput i)
        => useInComposerImpl(i);

    [HttpPost]
    [Route("api/getNextHint")]
    public IActionResult getNextHint([FromBody] GetNextHintInput i)
        => getNextHintImpl(i);

    [HttpPost]
    [Route("api/getCurrentHints")]
    public IActionResult getCurrentHints([FromBody] Credentials i)
        => getCurrentHintsImpl(i);

    [HttpPost]
    [Route("api/look")]
    public IActionResult look([FromBody] LookPickupRememberInput i)
        => lookPickupImpl(i, ispickup: false, isUseHere: false, isLook: true, isRemember: false);

    [HttpPost]
    [Route("api/pickup")]
    public IActionResult pickup([FromBody] LookPickupRememberInput i)
        => lookPickupImpl(i, ispickup: true, isUseHere: false, isLook: false, isRemember: false);

    [HttpPost]
    [Route("api/remember")]
    public IActionResult remember([FromBody] LookPickupRememberInput i)
        => lookPickupImpl(i, ispickup: false, isUseHere: false, isLook: false, isRemember: true);

    [HttpPost]
    [Route("api/replay_cut_scene")]
    public IActionResult replay_cut_scene([FromBody] ReplayCutSceneInput i)
        => replay_cut_scene_impl(i);

    [HttpPost]
    [Route("api/getNextAr")]
    public IActionResult getNextAr([FromBody] Credentials i)
        => getNextArImpl(i);

    [HttpPost]
    [Route("api/getPreviousCutSceneElement")]
    public IActionResult getPreviousCutSceneElement([FromBody] Credentials i)
        => getPreviousCutSceneElementImpl(i);

    [HttpPost]
    [Route("api/skipToEndOfCutScene")]
    public IActionResult skipToEndOfCutScene([FromBody] Credentials i)
        => skipToEndOfCutSceneImpl(i);

    [HttpPost]
    [Route("api/dev/reloadRoomGraphics")]
    public IActionResult reloadRoomGraphics([FromBody] ReloadRoomGraphicsInput input,
        [FromServices] IWebHostEnvironment environment, [FromServices] IConfiguration configuration)
    {
        // Same opt-in and loopback restriction as the local SceneEditor link.
        // Gate before authentication or filesystem access.
        var host = Request.Host.Host;
        var remote = HttpContext.Connection.RemoteIpAddress;
        if (environment.EnvironmentName != "Development" ||
            !string.Equals(configuration["Segusum:EnableSceneEditorLink"], "true", StringComparison.OrdinalIgnoreCase) ||
            !(string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
              host == "127.0.0.1" || host == "[::1]" || host == "::1") ||
            remote == null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
            return NotFound();

        if (input == null || string.IsNullOrWhiteSpace(input.roomId) || !input.curTime.HasValue)
            return BadRequest();

        // Require an existing bearer session. On cache eviction only, restore
        // the default autosave; no credential bootstrap or gameplay action.
        var authorization = Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !sessionStore.TryGet(authorization.Substring("Bearer ".Length).Trim(), out var session) ||
            (input.cred_gameId.HasValue && input.cred_gameId != session.GameId))
            return Ok(new ApiReturnVal { errore = "Session expired. Reload the game explicitly before refreshing graphics." });

        var found = eng.worldOfUser.TryGetValue(session.UserId, out var world);
        if (found && world != null && world.IsTutorialMode != input.tutorialMode)
        {
            // Local development diagnostics only. Never include bearer tokens,
            // credentials or other players' identities.
            const string reason = "tutorial mode mismatch";
            var details = $"No matching game in memory ({reason}). " +
                $"UserId={session.UserId}; SessionGameId={session.GameId}; RequestGameId={input.cred_gameId}; " +
                $"RequestedTutorial={input.tutorialMode}; CachedTutorial={world?.IsTutorialMode.ToString() ?? "n/a"}; " +
                $"CachedWorlds={eng.worldOfUser.Count}; Room={input.roomId}; Time={input.curTime}; PID={Environment.ProcessId}.";
            HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SegusumController>>()
                .LogWarning("{GraphicsReloadDiagnostic}", details);
            return Ok(new ApiReturnVal { errore = details });
        }

        try
        {
            var mode = PresentationModeContext.ResolveRequestHeader(
                Request.Headers[PresentationModeContext.RequestHeaderName].ToString());
            using var presentation = PresentationModeContext.Push(mode);
            if (!found || world == null)
                world = RestoreEvictedWorldForGraphics(session, input);
            return Ok(new ApiReturnVal
            {
                ret = world.ReloadCurrentRoomGraphics(input.roomId, input.curTime, mode != PresentationMode.Graphics)
            });
        }
        catch (Exception ex)
        {
            return Ok(new ApiReturnVal { errore = ex.Message });
        }
    }

    [HttpPost]
    [Route("api/loadGame")]
    public IActionResult loadGame([FromBody] Credentials i)
        => loadGameImpl(i);

    [HttpPost]
    [Route("api/talkAction")]
    public IActionResult talkAction([FromBody] AskQuestionInput i)
        => talkActionImpl(i);

    [HttpPost]
    [Route("api/markObjectivesSeen")]
    public IActionResult markObjectivesSeen([FromBody] ObjectivesSeenInput i)
        => objectivesSeenImpl(i);

    [HttpPost]
    [Route("api/markAdminNarrativeSeen")]
    public IActionResult markAdminNarrativeSeen([FromBody] AdminNarrativeSeenInput i)
        => markAdminNarrativeSeenImpl(i);
}

public sealed class ReloadRoomGraphicsInput : Credentials
{
    public string roomId { get; set; } = "";
}
