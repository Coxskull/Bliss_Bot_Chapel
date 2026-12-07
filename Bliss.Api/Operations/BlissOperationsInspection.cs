using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-019-T12: Bliss operations inspection feed for the independent Factory Inspection Captain
// and corrective register (Devin #514). Read-only observations from recorded Bliss evidence:
// counts only, no customer, order, payment or person identifiers, no live provider calls.
// Bliss never clears or closes anything: a finding is cleared only when a later independent
// inspection no longer observes it, and a source that could not be read covers its codes as
// NOT_VERIFIABLE so the register must not clear them. Nothing here approves, spends, renders,
// dispatches or contacts anyone.
public static class BlissOperationsInspection
{
    public const string Schema="alpha.bliss-operations-inspection/v1";
    public const string Owner="OWNER",Engineering="BLISS_ENGINEERING",Staff="BLISS_STAFF";

    public sealed record RenderExceptions(int Held,int HeldEligibleForReview,int Unreadable);
    public sealed record Finding(string Code,string Severity,string Subject,int Count,string Accountable,string Correction,string Basis);

    // Every code a source can raise; when the source is unavailable these are NOT_VERIFIABLE.
    public static readonly IReadOnlyDictionary<string,string[]> SourceCodes=new Dictionary<string,string[]>
    {
        ["STARTER_ORDERS"]=["BLISS_STARTER_OFFER_RECORD_INVALID","BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED","BLISS_STARTER_PAYMENT_LINK_REVIEW"],
        ["STARTER_RENDER_EXCEPTIONS"]=["BLISS_STARTER_RENDER_EXCEPTION_HELD","BLISS_STARTER_RENDER_EXCEPTION_UNREADABLE"],
        ["ACADEMY_QA"]=["BLISS_ACADEMY_QA_SAME_PRINCIPAL","BLISS_ACADEMY_QA_UNREADABLE","BLISS_ACADEMY_QA_WITHOUT_REASONS"]
    };

    public static List<Finding> StarterOrderFindings(StarterLifecycleEvidence.Gathered g)
    {
        var findings=new List<Finding>();
        var malformed=g.Facts.Count(x=>x.MalformedOffer);
        if(malformed>0)findings.Add(new("BLISS_STARTER_OFFER_RECORD_INVALID","HIGH","bliss:starter-offers",malformed,Engineering,
            "Engineering review of offer records that fail validation or binding; this report changes no record.","RECORDED_OFFER_VALIDATION"));
        var unattested=g.Facts.Count(x=>!x.MalformedOffer&&x.Accepted&&!x.Paid&&x.Provenance is null);
        if(unattested>0)findings.Add(new("BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED","MEDIUM","bliss:starter-offers",unattested,Owner,
            "Owner review of accepted unpaid offers. Attest provenance only with genuine evidence, never to clear this finding.","RECORDED_OFFER_PROVENANCE"));
        var unique=StarterCustomerLifecycle.UniqueIntents(g.Facts);
        var linkConflicts=g.Facts.Count(x=>!x.MalformedOffer&&x.Accepted&&x.Paid&&(x.PaymentIntentId is null||!unique.Contains(x.PaymentIntentId)));
        var review=linkConflicts+g.PaymentReviewRequired;
        if(review>0)findings.Add(new("BLISS_STARTER_PAYMENT_LINK_REVIEW","HIGH","bliss:starter-payments",review,Owner,
            "Staff review of reconciliation links that are unresolved, duplicated or REVIEW_REQUIRED; no payment, refund or record change.","SIGNED_RECEIPT_RECONCILIATION"));
        return findings;
    }

    public static List<Finding> RenderFindings(RenderExceptions r)
    {
        var findings=new List<Finding>();
        if(r.Held>0)findings.Add(new("BLISS_STARTER_RENDER_EXCEPTION_HELD","MEDIUM","bliss:starter-render",r.Held,Owner,
            "Owner decision on held render exceptions. No automatic retry; any recovery needs a separate owner authorization.","DURABLE_HELD_REVIEW_RECORDS"));
        if(r.Unreadable>0)findings.Add(new("BLISS_STARTER_RENDER_EXCEPTION_UNREADABLE","HIGH","bliss:starter-render",r.Unreadable,Engineering,
            "Engineering review of render exception records that fail validation.","DURABLE_HELD_REVIEW_RECORDS"));
        return findings;
    }

    public static List<Finding> QaFindings(PaidStarterCorrectionPlan.Tally t)
    {
        var findings=new List<Finding>();
        if(t.SamePrincipal>0)findings.Add(new("BLISS_ACADEMY_QA_SAME_PRINCIPAL","MEDIUM","bliss:academy-qa",t.SamePrincipal,Owner,
            "Independent re-review: the reviewer was the same principal as the requester (self-certification).","RECORDED_STAFF_QA"));
        if(t.Unreadable>0)findings.Add(new("BLISS_ACADEMY_QA_UNREADABLE","MEDIUM","bliss:academy-qa",t.Unreadable,Engineering,
            "Engineering review of QA records that do not bind to a canonical paid run.","RECORDED_STAFF_QA"));
        if(t.WithoutRecordedReasons>0)findings.Add(new("BLISS_ACADEMY_QA_WITHOUT_REASONS","LOW","bliss:academy-qa",t.WithoutRecordedReasons,Staff,
            "Record rejection reasons for REVISE/FAIL reviews so corrections can be learned.","RECORDED_STAFF_QA"));
        return findings;
    }

    public static Dictionary<string,object?> Project(StarterLifecycleEvidence.Gathered? orders,RenderExceptions? render,
        PaidStarterCorrectionPlan.Tally? qa,DateTimeOffset generatedUtc,bool live)
    {
        var findings=new List<Finding>();
        var sources=new List<Dictionary<string,object?>>();
        void Source(string name,bool available,IEnumerable<Finding> raised)
        {
            if(available)findings.AddRange(raised);
            sources.Add(new()
            {
                ["source"]=name,["status"]=available?"INSPECTED":"UNAVAILABLE",
                ["codes"]=SourceCodes[name],["clearable"]=available
            });
        }
        Source("STARTER_ORDERS",orders is not null,orders is null?Array.Empty<Finding>():StarterOrderFindings(orders).ToArray());
        Source("STARTER_RENDER_EXCEPTIONS",render is not null,render is null?Array.Empty<Finding>():RenderFindings(render).ToArray());
        Source("ACADEMY_QA",qa is not null,qa is null?Array.Empty<Finding>():QaFindings(qa).ToArray());
        var ordered=findings.OrderBy(f=>f.Code,StringComparer.Ordinal).ThenBy(f=>f.Subject,StringComparer.Ordinal).ToArray();
        var canonical=JsonSerializer.Serialize(new{schema=Schema,findings=ordered,sources},new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new()
        {
            ["schema"]=Schema,
            ["generated_utc"]=generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'"),
            ["environment"]=live?"live":"test",
            ["completeness"]=sources.All(x=>(string?)x["status"]=="INSPECTED")?"COMPLETE":"PARTIAL_SOURCES_UNAVAILABLE",
            ["report_sha256"]=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant(),
            ["findings"]=ordered,
            ["sources"]=sources,
            // Learning signal (not findings): recorded human QA outcomes by reason; rejected work is never a positive reference.
            ["learning"]=qa is null?null:new Dictionary<string,object?>
            {
                ["qa_reviews"]=qa.Reviews,["qa_pass"]=qa.Pass,["qa_revise"]=qa.Revise,["qa_fail"]=qa.Fail,
                ["by_rejection_code"]=qa.ByCode,["by_failed_gate"]=qa.ByFailedGate,["basis"]="RECORDED_STAFF_QA_ACA6"
            },
            ["not_inspected"]=new[]{"CURRENT_STRIPE_REVERSAL_STATE_NO_LIVE_CALLS","FACTORY_CUSTODY","COMMERCIAL_MATCHING"},
            ["closure_rule"]="CLEARED_ONLY_BY_A_LATER_INDEPENDENT_INSPECTION_THAT_NO_LONGER_OBSERVES_IT",
            ["authority"]=new Dictionary<string,bool>{["approve"]=false,["spend"]=false,["render"]=false,["dispatch"]=false,["outreach"]=false,["close"]=false}
        };
    }

    // A held exception is resolved once a package is recorded for its order. Unreadable rows are counted.
    public static async Task<RenderExceptions?> ReadRenderExceptionsAsync(BlissDbContext db,CancellationToken ct)
    {
        try{
            var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==StarterRenderException.Action).Take(501).ToArrayAsync(ct);
            if(rows.Length>500)return null;
            int held=0,eligible=0,unreadable=0;
            foreach(var row in rows)
            {
                var record=row.WorkspaceId is Guid workspace?StarterRenderException.Read(row,row.AdvertiserId,workspace):null;
                if(record is null){unreadable++;continue;}
                Guid package=StarterPackageEvidence.Id(record.OfferId),revised=StarterPackageEvidence.RevisionId(record.OfferId);
                if(await db.WeddingPlannerAuditEvents.AsNoTracking().AnyAsync(x=>x.Id==package||x.Id==revised,ct))continue;
                held++;if(record.HeldReviewEligible)eligible++;
            }
            return new(held,eligible,unreadable);
        }catch(Exception e) when(e is InvalidOperationException or DbUpdateException or System.Data.Common.DbException){return null;}
    }

    // Each source is read independently; one unavailable source never hides the others.
    public const int MaxQaReviews=2000;
    public static async Task<Dictionary<string,object?>> ReadAsync(BlissDbContext db,IHostEnvironment host,CancellationToken ct)
    {
        var orders=await StarterLifecycleEvidence.GatherAsync(db,host,ct);
        var render=await ReadRenderExceptionsAsync(db,ct);
        PaidStarterCorrectionPlan.Tally? qa;
        try{qa=await PaidStarterCorrectionPlan.ReadTallyAsync(db,MaxQaReviews,ct);}
        catch(Exception e) when(e is InvalidOperationException or DbUpdateException or System.Data.Common.DbException){qa=null;}
        return Project(orders,render,qa,DateTimeOffset.UtcNow,host.IsProduction());
    }
}
