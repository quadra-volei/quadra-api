using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Quadra.Infrastructure.Storage;
using Quadra.Modules.Profile.Application;
using Quadra.Modules.Profile.Contracts;
using Quadra.Modules.Profile.Validation;

namespace Quadra.Modules.Profile.Controllers;

/// <summary>
/// Thin controller for player-profile endpoints. Business logic lives in the handlers; this class
/// only orchestrates validation, calls the handler and maps HTTP concerns.
/// </summary>
[ApiController]
[Route("api/v1/profiles")]
[Authorize]
public sealed class ProfilesController : ControllerBase
{
    private readonly GetProfileHandler _getProfileHandler;
    private readonly UpdateProfileHandler _updateProfileHandler;
    private readonly GetMatchHistoryHandler _getMatchHistoryHandler;
    private readonly CreatePhotoUploadUrlHandler _createPhotoUploadUrlHandler;
    private readonly GetPlayerCardHandler _getPlayerCardHandler;
    private readonly IValidator<UpdateProfileRequest> _updateValidator;
    private readonly IValidator<PhotoUploadUrlRequest> _photoUploadValidator;
    private readonly IValidator<MatchHistoryQuery> _matchHistoryValidator;

    public ProfilesController(
        GetProfileHandler getProfileHandler,
        UpdateProfileHandler updateProfileHandler,
        GetMatchHistoryHandler getMatchHistoryHandler,
        CreatePhotoUploadUrlHandler createPhotoUploadUrlHandler,
        GetPlayerCardHandler getPlayerCardHandler,
        IValidator<UpdateProfileRequest> updateValidator,
        IValidator<PhotoUploadUrlRequest> photoUploadValidator,
        IValidator<MatchHistoryQuery> matchHistoryValidator)
    {
        _getProfileHandler = getProfileHandler;
        _updateProfileHandler = updateProfileHandler;
        _getMatchHistoryHandler = getMatchHistoryHandler;
        _createPhotoUploadUrlHandler = createPhotoUploadUrlHandler;
        _getPlayerCardHandler = getPlayerCardHandler;
        _updateValidator = updateValidator;
        _photoUploadValidator = photoUploadValidator;
        _matchHistoryValidator = matchHistoryValidator;
    }

    /// <summary>GET /api/v1/profiles/me</summary>
    [HttpGet("me")]
    public async Task<ActionResult<PlayerProfileResponse>> GetMe(CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        try
        {
            return Ok(await _getProfileHandler.HandleAsync(callerId, callerId, cancellationToken));
        }
        catch (ProfileNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>GET /api/v1/profiles/{userId}</summary>
    [HttpGet("{userId:guid}")]
    public async Task<ActionResult<PlayerProfileResponse>> GetById(
        Guid userId,
        CancellationToken cancellationToken)
    {
        Guid? callerId = TryGetCallerId(out var id) ? id : null;

        try
        {
            return Ok(await _getProfileHandler.HandleAsync(userId, callerId, cancellationToken));
        }
        catch (ProfileNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>PUT /api/v1/profiles/me</summary>
    [HttpPut("me")]
    public async Task<ActionResult<PlayerProfileResponse>> UpdateMe(
        [FromBody] UpdateProfileRequest request,
        [FromServices] IProfilePhotoStorage photoStorage,
        CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var validationContext = new ValidationContext<UpdateProfileRequest>(request)
        {
            RootContextData = { [UpdateProfileRequestValidator.CallerIdKey] = callerId },
        };

        var validation = await _updateValidator.ValidateAsync(validationContext, cancellationToken);
        if (!validation.IsValid)
        {
            return ValidationFailure(validation);
        }

        // The key is the caller's (validator); the uploaded object must also fit the limit (SEC-13)
        // and is published under users/{callerId}/avatar/, the key stored (DECISIONS #119).
        if (!string.IsNullOrEmpty(request.PhotoObjectKey))
        {
            var photo = await photoStorage.PublishPhotoAsync(request.PhotoObjectKey, callerId, PhotoKind.Avatar, cancellationToken);
            if (photo is null)
            {
                ModelState.AddModelError(nameof(request.PhotoObjectKey), "The photo is missing, larger than 10 MB or refused by the content check.");
                var refused = ProblemDetailsFactory.CreateValidationProblemDetails(HttpContext, ModelState);
                refused.Extensions[PhotoProblem.CodeKey] = PhotoProblem.PhotoRefused;
                return BadRequest(refused);
            }

            request = request with { PhotoObjectKey = photo };
        }

        try
        {
            return Ok(await _updateProfileHandler.HandleAsync(callerId, request, cancellationToken));
        }
        catch (ProfileNotFoundException)
        {
            return NotFound();
        }
        catch (ProfileUpdateRejectedException ex)
        {
            ModelState.AddModelError(ex.Field, ex.Message);
            return ValidationProblem(ModelState);
        }
        catch (HandleAlreadyTakenException ex)
        {
            return Conflict(new ProblemDetails { Detail = ex.Message });
        }
    }

    /// <summary>
    /// GET /api/v1/profiles/handle-availability?handle=… — whether the caller can use a handle
    /// (free, or already their own). 400 when the handle is not well-formed.
    /// </summary>
    [HttpGet("handle-availability")]
    public async Task<ActionResult<HandleAvailabilityResponse>> GetHandleAvailability(
        [FromQuery] string? handle,
        CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        if (!ProfileHandle.IsValid(handle))
        {
            ModelState.AddModelError(nameof(handle), ProfileHandle.RuleMessage);
            return ValidationProblem(ModelState);
        }

        return Ok(await _getProfileHandler.CheckHandleAsync(handle!, callerId, cancellationToken));
    }

    /// <summary>POST /api/v1/profiles/me/photo/upload-url</summary>
    [HttpPost("me/photo/upload-url")]
    [EnableRateLimiting(Quadra.Modules.Profile.DependencyInjection.ProfileModuleExtensions.PhotoUploadRateLimitPolicy)]
    public async Task<ActionResult<PhotoUploadUrlResponse>> CreatePhotoUploadUrl(
        [FromBody] PhotoUploadUrlRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var validation = await _photoUploadValidator.ValidateAsync(request, cancellationToken);
        if (!validation.IsValid)
        {
            return ValidationFailure(validation);
        }

        try
        {
            var response = await _createPhotoUploadUrlHandler.HandleAsync(
                callerId, request.ContentType, cancellationToken);

            return StatusCode(StatusCodes.Status201Created, response);
        }
        catch (ProfilePhotoStorageUnavailableException)
        {
            // No object storage in this environment: photos are optional, everything else works.
            return Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Profile photos are not available in this environment.");
        }
    }

    /// <summary>GET /api/v1/profiles/me/match-history</summary>
    [HttpGet("me/match-history")]
    public async Task<ActionResult<PagedResponse<MatchHistoryEntryResponse>>> GetMyMatchHistory(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        return await GetMatchHistoryAsync(callerId, callerId, page, pageSize, cancellationToken);
    }

    /// <summary>GET /api/v1/profiles/{userId}/match-history</summary>
    [HttpGet("{userId:guid}/match-history")]
    public async Task<ActionResult<PagedResponse<MatchHistoryEntryResponse>>> GetMatchHistoryById(
        Guid userId,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        return await GetMatchHistoryAsync(userId, callerId, page, pageSize, cancellationToken);
    }

    /// <summary>GET /api/v1/profiles/me/card</summary>
    [HttpGet("me/card")]
    public async Task<ActionResult<PlayerCardResponse>> GetMyCard(CancellationToken cancellationToken)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        return await GetCardAsync(callerId, cancellationToken);
    }

    /// <summary>GET /api/v1/profiles/{userId}/card</summary>
    [HttpGet("{userId:guid}/card")]
    public async Task<ActionResult<PlayerCardResponse>> GetCardById(
        Guid userId,
        CancellationToken cancellationToken)
    {
        return await GetCardAsync(userId, cancellationToken);
    }

    // --- Private helpers ---

    private async Task<ActionResult<PlayerCardResponse>> GetCardAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _getPlayerCardHandler.HandleAsync(userId, cancellationToken));
        }
        catch (ProfileNotFoundException)
        {
            return NotFound();
        }
        catch (CardNotGeneratedException ex)
        {
            return Conflict(new ProblemDetails { Detail = ex.Message });
        }
    }

    private async Task<ActionResult<PagedResponse<MatchHistoryEntryResponse>>> GetMatchHistoryAsync(
        Guid userId,
        Guid callerId,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = new MatchHistoryQuery(page, pageSize);
        var validation = await _matchHistoryValidator.ValidateAsync(query, cancellationToken);
        if (!validation.IsValid)
        {
            return ValidationFailure(validation);
        }

        try
        {
            return Ok(await _getMatchHistoryHandler.HandleAsync(userId, callerId, page, pageSize, cancellationToken));
        }
        catch (ProfileNotFoundException)
        {
            return NotFound();
        }
    }

    private ActionResult ValidationFailure(FluentValidation.Results.ValidationResult validation)
    {
        foreach (var failure in validation.Errors)
        {
            ModelState.AddModelError(failure.PropertyName, failure.ErrorMessage);
        }

        return ValidationProblem(ModelState);
    }

    private bool TryGetCallerId(out Guid callerId)
    {
        var value = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(value, out callerId);
    }
}
