using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Bliss.Api.Operations;

// AGM-019-T12: Bliss operations inspection feed for the independent Factory Inspection Captain
// and its corrective register (Devin #514). Read-only observations from recorded Bliss evidence:
// counts only, no customer, order, payment or person identifiers, no live provider calls.
// Bliss never clears or closes anything. These are aggregate counts: a finding that disappears
// from a later envelope is NOT evidence of correction, because the underlying records may have
// vanished, been reclassified or left the active scope (a match no longer active, a row that no
// longer validates). Aggregate absence alone never closes any finding; closure needs positive,
// attributable resolution evidence outside this feed. `clearable` only states coverage: the
// source was fully read and validated (status INSPECTED), so its absence is at least observable;
// it never proves a correction. Nothing here approves, spends, renders, dispatches or contacts anyone.
public static class BlissOperationsInspection
{
    // AGM-015 T10: v2 = v1 plus the count-only market_supply_demand block (MarketSupplyDemand), bound into both digests.
    // Receiver first: the Factory receiver and the factory-inspection workflow script accept v1 and v2 before this ships.
    // AGM-015 T12: v3 = v2 plus opaque per-defect tokens on the two codes that have a genuine correction event, and the
    // positive, attributable resolutions of those defects, all bound into both digests (lines-v3). Receiver first: the
    // Factory receiver and the factory-inspection workflow script accept v1, v2 and v3 before this ships.
    public const string Schema="alpha.bliss-operations-inspection/v3";
    public const string CanonicalVersion="lines-v3";
    public const int MaxAgeSeconds=300;
    // Value only (wire key and type unchanged): absence never closes; clearable means coverage, not correction.
    public const string ClosureRule="AGGREGATE_ABSENCE_NEVER_CLOSES_A_FINDING_EVERY_RETAINED_DEFECT_NEEDS_ITS_OWN_RESOLUTION_CLEARABLE_MEANS_COVERAGE_ONLY";
    // Codes with a per-defect positive resolution mechanism, the only evidence that resolves one, and who records it.
    // Every other code cannot close from this feed. Must equal the Factory receiver's RESOLVABLE.
    public const string ProvenanceCode="BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED",HeldRenderCode="BLISS_STARTER_RENDER_EXCEPTION_HELD";
    public static readonly IReadOnlyDictionary<string,(string Evidence,string AttributedTo)> Resolvable=new Dictionary<string,(string,string)>
    {
        [ProvenanceCode]=("IMMUTABLE_PROVENANCE_ATTESTATION","OPERATOR"),
        [HeldRenderCode]=("VALIDATED_PACKAGE_FOR_BOUND_ORDER","STAFF")
    };
    public const int MaxDefects=50,MaxResolutions=100;
    // sha256 of a domain-separated internal row id: opaque, not reversible to any customer or order, stable per defect.
    public static string DefectToken(string code,Guid id)=>Sha("alpha.bliss-defect/v1|"+code+"|"+id.ToString("N"));
    public const string Owner="OWNER",Engineering="BLISS_ENGINEERING",Staff="BLISS_STAFF";
    public const string Current="CURRENT_STATE",History="ALL_RECORDED_HISTORY_IMMUTABLE";
    public const string Inspected="INSPECTED",Partial="PARTIAL",Unavailable="UNAVAILABLE";

    // Defects: one opaque token per counted defect, only for a resolvable code and only when every instance is known and
    // within MaxDefects (DefectsComplete); otherwise null and false, so no record can close from an incomplete list.
    public sealed record Finding(string Code,string Severity,string Subject,int Count,string Accountable,string Correction,string Basis,string Scope,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.Never)] string[]? Defects=null,
        [property:JsonPropertyName("defects_complete")] bool DefectsComplete=false);
    // Positive, attributable resolution of one defect: the immutable correction event, as an opaque digest.
    public sealed record Resolution([property:JsonPropertyName("code")] string Code,[property:JsonPropertyName("subject")] string Subject,
        [property:JsonPropertyName("defect")] string Defect,[property:JsonPropertyName("evidence")] string Evidence,
        [property:JsonPropertyName("attributed_to")] string AttributedTo,[property:JsonPropertyName("evidence_sha256")] string EvidenceSha256);
    public sealed record ResolvedException(Guid ExceptionRowId,string EvidenceSha256);
    static Finding WithDefects(Finding f,IReadOnlyCollection<Guid>? ids)
    {
        var complete=ids is not null&&ids.Count==f.Count&&f.Count<=MaxDefects;
        return f with{Defects=complete?ids!.Select(x=>DefectToken(f.Code,x)).OrderBy(x=>x,StringComparer.Ordinal).ToArray():null,DefectsComplete=complete};
    }
    public sealed record Coverage(int RowsRead,int Unvalidated);
    public sealed record RenderExceptions(int Held,int HeldEligibleForReview,int Unreadable,int Unverifiable,int RowsRead,
        IReadOnlyList<Guid>? HeldIds=null,IReadOnlyList<ResolvedException>? Resolved=null);
    public sealed record Matching(int VerifiedMatches,int ReviewRequired);

    // Fixed source order and the codes each can raise; when a source is not INSPECTED these codes
    // are not verifiable and must not be cleared.
    public static readonly (string Source,string[] Codes)[] Sources=
    [
        ("STARTER_ORDERS",new[]{"BLISS_STARTER_OFFER_RECORD_INVALID","BLISS_STARTER_OFFER_PROVENANCE_UNATTESTED","BLISS_STARTER_PAYMENT_LINK_REVIEW"}),
        ("STARTER_RENDER_EXCEPTIONS",new[]{"BLISS_STARTER_RENDER_EXCEPTION_HELD","BLISS_STARTER_RENDER_EXCEPTION_UNVERIFIABLE"}),
        ("ACADEMY_QA",new[]{"BLISS_ACADEMY_QA_SAME_PRINCIPAL","BLISS_ACADEMY_QA_IDENTITY_UNKNOWN","BLISS_ACADEMY_QA_UNREADABLE","BLISS_ACADEMY_QA_WITHOUT_REASONS"}),
        ("COMMERCIAL_MATCHING",new[]{"BLISS_MATCH_REVIEW_REQUIRED"})
    ];

    public static List<Finding> StarterOrderFindings(StarterLifecycleEvidence.Gathered g)
    {
        var findings=new List<Finding>();
        var malformed=g.Facts.Count(x=>x.MalformedOffer);
        if(malformed>0)findings.Add(new("BLISS_STARTER_OFFER_RECORD_INVALID","HIGH","bliss:starter-offers",malformed,Engineering,
            "Engineering review of offer records that fail validation or binding; this report changes no record.","RECORDED_OFFER_VALIDATION",Current));
        var unattestedFacts=g.Facts.Where(x=>!x.MalformedOffer&&x.Accepted&&!x.Paid&&x.Provenance is null).ToArray();
        if(unattestedFacts.Length>0)findings.Add(WithDefects(new(ProvenanceCode,"MEDIUM","bliss:starter-offers",unattestedFacts.Length,Owner,
            "Owner review of accepted unpaid offers. Attest provenance only with genuine evidence, never to clear this finding.","RECORDED_OFFER_PROVENANCE",Current),
            unattestedFacts.All(x=>x.OfferId is not null)?unattestedFacts.Select(x=>x.OfferId!.Value).Distinct().ToArray():null));
        var unique=StarterCustomerLifecycle.UniqueIntents(g.Facts);
        var conflicts=g.Facts.Count(x=>!x.MalformedOffer&&x.Accepted&&x.Paid&&(x.PaymentIntentId is null||!unique.Contains(x.PaymentIntentId)));
        if(conflicts+g.PaymentReviewRequired>0)findings.Add(new("BLISS_STARTER_PAYMENT_LINK_REVIEW","HIGH","bliss:starter-payments",conflicts+g.PaymentReviewRequired,Owner,
            "Staff review of reconciliation links that are unresolved, duplicated or REVIEW_REQUIRED; no payment, refund or record change.","SIGNED_RECEIPT_RECONCILIATION",Current));
        return findings;
    }

    public static List<Finding> RenderFindings(RenderExceptions r)
    {
        var findings=new List<Finding>();
        if(r.Held>0)findings.Add(WithDefects(new(HeldRenderCode,"MEDIUM","bliss:starter-render",r.Held,Owner,
            "Owner decision on held render exceptions. No automatic retry; any recovery needs a separate owner authorization.","DURABLE_HELD_REVIEW_RECORDS",Current),
            r.HeldIds?.Distinct().ToArray()));
        if(r.Unreadable+r.Unverifiable>0)findings.Add(new("BLISS_STARTER_RENDER_EXCEPTION_UNVERIFIABLE","HIGH","bliss:starter-render",r.Unreadable+r.Unverifiable,Engineering,
            "Engineering review of render exception records that fail validation or whose order binding cannot be verified.","DURABLE_HELD_REVIEW_RECORDS",Current));
        return findings;
    }

    // QA records are immutable history: these findings describe recorded reviews, not current state.
    public static List<Finding> QaFindings(PaidStarterCorrectionPlan.Tally t)
    {
        var findings=new List<Finding>();
        if(t.SamePrincipal>0)findings.Add(new("BLISS_ACADEMY_QA_SAME_PRINCIPAL","MEDIUM","bliss:academy-qa",t.SamePrincipal,Owner,
            "Independent re-review: the reviewer was the same principal as the requester (self-certification).","RECORDED_STAFF_QA",History));
        if(t.UnknownIdentity>0)findings.Add(new("BLISS_ACADEMY_QA_IDENTITY_UNKNOWN","MEDIUM","bliss:academy-qa",t.UnknownIdentity,Owner,
            "Reviewer identity cannot be compared with the requester, so these reviews are not independent passes.","RECORDED_STAFF_QA",History));
        if(t.Unreadable>0)findings.Add(new("BLISS_ACADEMY_QA_UNREADABLE","MEDIUM","bliss:academy-qa",t.Unreadable,Engineering,
            "Engineering review of QA records that do not bind to a canonical paid run.","RECORDED_STAFF_QA",History));
        if(t.WithoutRecordedReasons>0)findings.Add(new("BLISS_ACADEMY_QA_WITHOUT_REASONS","LOW","bliss:academy-qa",t.WithoutRecordedReasons,Staff,
            "Record rejection reasons for REVISE/FAIL reviews so corrections can be learned.","RECORDED_STAFF_QA",History));
        return findings;
    }

    public static List<Finding> MatchingFindings(Matching m)
    {
        var findings=new List<Finding>();
        if(m.ReviewRequired>0)findings.Add(new("BLISS_MATCH_REVIEW_REQUIRED","MEDIUM","bliss:commercial-matching",m.ReviewRequired,Staff,
            "Staff review of verified matches marked REVIEW_REQUIRED; this report forms, approves or contacts nothing.","RECORDED_MATCH_STATUS",Current));
        return findings;
    }

    // Exact canonical bytes (UTF-8, LF-separated, no trailing newline) for independent recomputation:
    //   schema / canonical_version / [generated_utc=…] / [environment=…]
    //   S|source|status|clearable(0/1)|rows_read|unvalidated   (fixed source order; "-" when unavailable)
    //   F|code|subject|severity|count|accountable|scope         (ordinal by code, then subject)
    //   D|status|reason|rule_version|algorithm_version  then  M|market|demand|compatible|paired|without|supply  (v2, fixed bucket order)
    // lines-v3: each F line ends with |defects_complete(1/0); after all F lines and before the D/M lines:
    //   X|code|subject|defect                                        (finding order, then token order)
    //   R|code|subject|defect|evidence|attributed_to|evidence_sha256  (ordinal by code, subject, defect)
    // observation_sha256 omits generated_utc and environment; envelope_sha256 includes both.
    public static string Canonical(IReadOnlyList<Dictionary<string,object?>> sources,IReadOnlyList<Finding> findings,string? generatedUtc,string? environment,
        Dictionary<string,object?> market,IReadOnlyList<Resolution>? resolutions=null)
    {
        var lines=new List<string>{Schema,CanonicalVersion};
        if(generatedUtc is not null)lines.Add("generated_utc="+generatedUtc);
        if(environment is not null)lines.Add("environment="+environment);
        foreach(var s in sources)lines.Add(string.Join('|',"S",s["source"],s["status"],(bool)s["clearable"]!?"1":"0",s["rows_read"]??"-",s["unvalidated"]??"-"));
        foreach(var f in findings)lines.Add(string.Join('|',"F",f.Code,f.Subject,f.Severity,f.Count,f.Accountable,f.Scope,f.DefectsComplete?"1":"0"));
        foreach(var f in findings)foreach(var d in f.Defects??[])lines.Add(string.Join('|',"X",f.Code,f.Subject,d));
        foreach(var r in resolutions??[])lines.Add(string.Join('|',"R",r.Code,r.Subject,r.Defect,r.Evidence,r.AttributedTo,r.EvidenceSha256));
        lines.AddRange(MarketSupplyDemand.CanonicalLines(market));
        return string.Join('\n',lines);
    }
    public static string Sha(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static Dictionary<string,object?> Project(StarterLifecycleEvidence.Gathered? orders,RenderExceptions? render,
        PaidStarterCorrectionPlan.Tally? qa,Matching? matching,DateTimeOffset generatedUtc,bool live,Dictionary<string,object?>? market=null)
    {
        market??=MarketSupplyDemand.Unknown("READ_FAILED");
        var findings=new List<Finding>();
        var sources=new List<Dictionary<string,object?>>();
        void Source(int index,Coverage? coverage,IEnumerable<Finding> raised)
        {
            var (name,codes)=Sources[index];
            var status=coverage is null?Unavailable:coverage.Unvalidated>0?Partial:Inspected;
            if(coverage is not null)findings.AddRange(raised);
            sources.Add(new()
            {
                ["source"]=name,["status"]=status,["clearable"]=status==Inspected,
                ["rows_read"]=coverage?.RowsRead,["unvalidated"]=coverage?.Unvalidated,["codes"]=codes
            });
        }
        Source(0,orders is null?null:new(orders.Facts.Count,orders.Facts.Count(x=>x.MalformedOffer)),
            orders is null?Array.Empty<Finding>():StarterOrderFindings(orders).ToArray());
        Source(1,render is null?null:new(render.RowsRead,render.Unreadable+render.Unverifiable),
            render is null?Array.Empty<Finding>():RenderFindings(render).ToArray());
        Source(2,qa is null?null:new(qa.Reviews,qa.Unreadable),qa is null?Array.Empty<Finding>():QaFindings(qa).ToArray());
        Source(3,matching is null?null:new(matching.VerifiedMatches,0),matching is null?Array.Empty<Finding>():MatchingFindings(matching).ToArray());
        var ordered=findings.OrderBy(f=>f.Code,StringComparer.Ordinal).ThenBy(f=>f.Subject,StringComparer.Ordinal).ToArray();
        var resolutions=Resolutions(orders,render,sources);
        var generated=generatedUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'");
        var environment=live?"live":"test";
        return new()
        {
            ["schema"]=Schema,
            ["canonical_version"]=CanonicalVersion,
            ["generated_utc"]=generated,
            ["environment"]=environment,
            ["completeness"]=sources.All(x=>(string?)x["status"]==Inspected)?"COMPLETE":"PARTIAL_OR_UNAVAILABLE_SOURCES",
            ["observation_sha256"]=Sha(Canonical(sources,ordered,null,null,market,resolutions)),
            ["envelope_sha256"]=Sha(Canonical(sources,ordered,generated,environment,market,resolutions)),
            ["findings"]=ordered,
            ["sources"]=sources,
            // Positive, attributable per-defect correction evidence. Bliss resolves nothing itself: the Factory register
            // decides whether every defect it retained for a record is resolved.
            ["resolutions"]=resolutions,
            // Learning signal (not findings): recorded human QA outcomes by reason; rejected work is never a positive reference.
            ["learning"]=qa is null?null:new Dictionary<string,object?>
            {
                ["qa_reviews"]=qa.Reviews,["qa_pass"]=qa.Pass,["qa_revise"]=qa.Revise,["qa_fail"]=qa.Fail,
                ["by_rejection_code"]=qa.ByCode,["by_failed_gate"]=qa.ByFailedGate,["basis"]="RECORDED_STAFF_QA_ACA6",["scope"]=History
            },
            ["not_inspected"]=new[]{"CURRENT_STRIPE_REVERSAL_STATE_NO_LIVE_CALLS","FACTORY_CUSTODY"},
            ["freshness"]=new Dictionary<string,object?>{["max_age_seconds"]=MaxAgeSeconds,["replay"]="REJECT_IF_NOT_NEWER_THAN_LAST_ACCEPTED_FOR_ENVIRONMENT"},
            ["closure_rule"]=ClosureRule,
            ["authority"]=new Dictionary<string,bool>{["approve"]=false,["spend"]=false,["render"]=false,["dispatch"]=false,["outreach"]=false,["close"]=false},
            // Counts per declared market only: retained verified demand vs compatible placeable supply; not orders, intent or revenue.
            ["market_supply_demand"]=market
        };
    }

    // Evidence is published only from a fully INSPECTED source; otherwise it is absent and nothing can close. Beyond
    // MaxResolutions nothing is published, so nothing can close from a partial list.
    public static IReadOnlyList<Resolution> Resolutions(StarterLifecycleEvidence.Gathered? orders,RenderExceptions? render,
        IReadOnlyList<Dictionary<string,object?>> sources)
    {
        var list=new List<Resolution>();
        Resolution For(string code,string subject,Guid id,string evidence)=>
            new(code,subject,DefectToken(code,id),Resolvable[code].Evidence,Resolvable[code].AttributedTo,evidence);
        if(orders is not null&&(string?)sources[0]["status"]==Inspected)
            foreach(var a in orders.ProvenanceAttestations??[])list.Add(For(ProvenanceCode,"bliss:starter-offers",a.OfferId,a.EvidenceSha256));
        if(render is not null&&(string?)sources[1]["status"]==Inspected)
            foreach(var x in render.Resolved??[])list.Add(For(HeldRenderCode,"bliss:starter-render",x.ExceptionRowId,x.EvidenceSha256));
        var unique=list.GroupBy(r=>(r.Code,r.Defect)).Select(g=>g.First()).ToList();
        return unique.Count>MaxResolutions?Array.Empty<Resolution>()
            :unique.OrderBy(r=>r.Code,StringComparer.Ordinal).ThenBy(r=>r.Subject,StringComparer.Ordinal).ThenBy(r=>r.Defect,StringComparer.Ordinal).ToArray();
    }

    // One consistent snapshot. A held exception is resolved only by a validated package (original, or
    // the delivered revision) for the same bound order and reconciliation; anything that cannot be
    // bound is unverifiable, never resolved.
    public static async Task<RenderExceptions?> ReadRenderExceptionsAsync(BlissDbContext db,CancellationToken ct)
    {
        try{
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
            var rows=await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x=>x.Action==StarterRenderException.Action).Take(501).ToArrayAsync(ct);
            if(rows.Length>500)return null;
            int held=0,eligible=0,unreadable=0,unverifiable=0;var heldIds=new List<Guid>();var resolved=new List<ResolvedException>();
            foreach(var row in rows)
            {
                var record=row.WorkspaceId is Guid workspace?StarterRenderException.Read(row,row.AdvertiserId,workspace):null;
                if(record is null){unreadable++;continue;}
                var offerId=record.OfferId;
                var offer=await db.WeddingPlannerAuditEvents.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==offerId
                    &&x.Action==StarterServiceOffer.OfferAction&&x.Outcome=="OFFERED"&&x.ActorType=="OPERATOR",ct);
                var terms=StarterServiceOffer.Parse(offer?.Detail);
                if(terms is null){unverifiable++;continue;}
                var accepted=await StarterServiceOffer.CurrentAccepted(db,terms.CampaignId,offerId,ct);
                var progress=accepted is null?null:await StarterServiceOffer.OrderProgressReference(db,accepted,terms.CampaignId,ct);
                if(accepted is null||accepted.AdvertiserId!=row.AdvertiserId||accepted.WorkspaceId!=row.WorkspaceId
                    ||progress?.ReconciliationId!=record.ReconciliationId){unverifiable++;continue;}
                var original=await StarterPackageEvidence.Recorded(db,terms,accepted,record.ReconciliationId,ct);
                var revision=original is null?null:await StarterPackageEvidence.RecordedRevision(db,accepted,original,ct);
                var revised=revision is null||original is null?null
                    :await StarterPackageEvidence.RecordedRevised(db,terms,accepted,record.ReconciliationId,original,ct);
                if(original is not null&&(revision is null||revised is not null))
                {   // A validated package resolves it: bind the exception row and the package evidence row it resolved with.
                    resolved.Add(new(row.Id,Sha(row.Id.ToString("N")+"|"+(revised??original).EvidenceId.ToString("N"))));continue;
                }
                held++;heldIds.Add(row.Id);if(record.HeldReviewEligible)eligible++;
            }
            await tx.CommitAsync(ct);
            return new(held,eligible,unreadable,unverifiable,rows.Length,heldIds,resolved);
        }catch(Exception e) when(e is InvalidOperationException or DbUpdateException or System.Data.Common.DbException){return null;}
    }

    // Verified, active matches only (as in the staff list); a bounded count, no match is formed or changed.
    public static async Task<Matching?> ReadMatchingAsync(BlissDbContext db,CancellationToken ct)
    {
        try{
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead,ct);
            var verified=db.BlissMatches.AsNoTracking().Where(m=>m.Creator.AuthorityStatus=="VERIFIED"
                &&m.AdvertiserOpportunity.AuthorityStatus=="VERIFIED"&&m.AdvertiserOpportunity.Status=="ACTIVE"
                &&m.AdvertiserOpportunity.AdvertiserProgram.Status=="ACTIVE");
            var total=await verified.CountAsync(ct);
            var review=await verified.CountAsync(m=>m.Status==Bliss.Domain.Common.EntityStatuses.ReviewRequired,ct);
            await tx.CommitAsync(ct);
            return new(total,review);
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
        var matching=await ReadMatchingAsync(db,ct);
        var now=DateTimeOffset.UtcNow;
        var market=await MarketSupplyDemand.ReadAsync(db,now.UtcDateTime,ct);
        return Project(orders,render,qa,matching,now,host.IsProduction(),market);
    }
}
