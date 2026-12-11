using Bliss.Api.Security;
using Bliss.Api.Operations;
using Bliss.Domain.AdvertisingRealEstate;
using Bliss.Domain.CreativeAcademy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Bliss.Api.Controllers;

[ApiController]
[Route("api/operations/blueprint")]
public sealed class BlueprintPhaseController(BlueprintPhaseService phases) : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = BlissAuthorization.StaffReadPolicy)]
    public async Task<ActionResult> Read(CancellationToken cancellationToken)
    {
        var reading = await phases.ReadAsync(cancellationToken);
        var retrieval = phases.Retrieve("auto-parts", reading.References, ["lighting", "typography"]);
        return Ok(Body(reading, retrieval, null));
    }

    [HttpGet("joint-acceptance")]
    [Authorize(Policy = BlissAuthorization.StaffReadPolicy)]
    public async Task<ActionResult<JointAcceptanceReading>> Joint(CancellationToken cancellationToken) =>
        Ok(await phases.ReadJointAsync(cancellationToken));

    [HttpPost("ask")]
    [Authorize(Policy = BlissAuthorization.WritePolicy)]
    public async Task<ActionResult> Ask([FromBody] BlueprintAskRequest? request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request?.Message))
        {
            return BadRequest(new
            {
                error = "Ask Alpha needs the advertiser's words. No inventory was invented.",
                inventedProduct = false,
                inventedPrice = false,
                modelCalls = 0,
                campaignReady = false,
                delivery = "NOT_SENT"
            });
        }

        var turn = await phases.AskAsync(request.Message, cancellationToken);
        var reading = await phases.ReadAsync(cancellationToken);
        return Ok(Body(reading, null, turn));
    }

    [HttpPost("adapt")]
    [Authorize(Policy = BlissAuthorization.WritePolicy)]
    public async Task<ActionResult> Adapt([FromBody] BlueprintAdaptRequest? request, CancellationToken cancellationToken)
    {
        try
        {
            var result = await phases.AdaptAsync(request, cancellationToken);
            return Ok(new
            {
                adaptation = result.Adaptation,
                similarity = result.Similarity,
                workers = result.Workers,
                modelCalls = result.ModelCalls,
                campaignReady = result.CampaignReady,
                delivery = result.Delivery
            });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new
            {
                error = ex.Message,
                modelCalls = 0,
                campaignReady = false,
                delivery = "NOT_SENT"
            });
        }
    }

    [HttpGet("references/{referenceId}/image")]
    [Authorize(Policy = BlissAuthorization.StaffReadPolicy)]
    public ActionResult ReferenceImage(string referenceId) => Image(phases.OpenReference(referenceId));

    [HttpGet("showcases/{showcaseId}/image")]
    [Authorize(Policy = BlissAuthorization.StaffReadPolicy)]
    public ActionResult ShowcaseImage(string showcaseId) => Image(phases.OpenShowcase(showcaseId));

    [HttpGet("unassigned/{*fileName}")]
    [Authorize(Policy = BlissAuthorization.StaffReadPolicy)]
    public ActionResult UnassignedImage(string fileName) => Image(phases.OpenUnassigned(fileName));

    private ActionResult Image(BlueprintFile? file)
    {
        if (file is null)
        {
            return NotFound(new
            {
                error = "No stored image matches that id. Nothing was invented.",
                invented = false,
                delivery = "NOT_SENT"
            });
        }

        return PhysicalFile(file.FullPath, file.ContentType);
    }

    private static object Body(BlueprintReading reading, ReferenceRetrieval? retrieval, CatalogTurn? turn)
    {
        var uploaded = reading.References.Count(item => item.AssetPresent);
        return new
        {
            amendmentStatus = reading.Catalog.AmendmentStatus,
            notice = reading.Catalog.Notice,
            modelCalls = 0,
            campaignReady = false,
            greenMeansSend = false,
            delivery = "NOT_SENT",
            economics = reading.Catalog.Economics,
            creatorAuthorized = reading.Catalog.CreatorAuthorized,
            geometryStatus = reading.Catalog.Slots.All(slot =>
                slot.Width > 0 && slot.Height > 0 && slot.OriginX >= 0 && slot.OriginY >= 0 && slot.Area > 0)
                ? RealEstateCatalog.Recorded
                : RealEstateCatalog.Unrecorded,
            slots = reading.Catalog.Slots,
            products = reading.Catalog.Products,
            showcases = reading.Catalog.Showcases,
            deliveries = reading.Catalog.Deliveries,
            qualityDnaVersion = ReferenceLibrary.QualityDnaVersion,
            qualityDna = reading.QualityDna,
            doNotProduce = reading.DoNotProduce,
            regressionBriefs = reading.RegressionBriefs,
            regressionStatus = reading.Regression.Status,
            regression = reading.Regression,
            regressionBaselineSource = "assets/alpha-prototypes/OWNER-REGRESSION-BASELINES.tsv",
            references = new
            {
                expected = 50,
                registered = reading.References.Count,
                uploaded,
                awaitingUpload = reading.References.Count - uploaded,
                active = reading.References.Count(item => item.Lifecycle == ReferenceLibrary.Active && item.AssetPresent),
                items = reading.References
            },
            unassigned = reading.Unassigned,
            ownerNeeds = new
            {
                source = "assets/alpha-prototypes/OWNER-NEEDS.tsv",
                open = reading.OwnerNeeds.Count(item => item.Status == OwnerNeeds.Open),
                supplied = reading.OwnerNeeds.Count(item => item.Status == OwnerNeeds.Supplied),
                items = reading.OwnerNeeds
            },
            quality = new
            {
                version = ReferenceLibrary.QualityDnaVersion,
                status = ReferenceLibrary.Unclassified,
                attributes = ReferenceLibrary.UnclassifiedAttributes(),
                allowedGrades = ReferenceLibrary.QualityGrades,
                lifecycles = ReferenceLibrary.Lifecycles
            },
            sampleRetrieval = retrieval,
            turn
        };
    }
}

public sealed record BlueprintAskRequest(string? Message);
