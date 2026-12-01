using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;

public sealed class StarterPackageEvidenceTests
{
    [Fact]
    public void Exact_six_distinct_outputs_are_bound_to_order_and_reconciliation()
    {
        var terms=new StarterServiceOffer.Terms(Guid.NewGuid(),new string('a',64),StarterServiceOffer.CurrentScope,"Terms",14900,"usd",StarterServiceOffer.CurrentPackageVersion);
        var accepted=new StarterServiceOffer.Accepted(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        var reconciliation=Guid.NewGuid();
        var outputs=StarterServiceOffer.Package(terms)!.Outputs.Select((x,i)=>new StarterPackageEvidence.Output(x.Id,new string((char)('a'+i),64))).ToArray();
        var canonical=StarterPackageEvidence.Canonical(terms,accepted.VersionId,reconciliation,outputs);
        Assert.NotNull(canonical);
        Assert.Equal(canonical,StarterPackageEvidence.Canonical(terms,accepted.VersionId,reconciliation,outputs.Reverse().ToArray()));
        Assert.Null(StarterPackageEvidence.Canonical(terms,accepted.VersionId,reconciliation,outputs.Take(5).ToArray()));
        Assert.Null(StarterPackageEvidence.Canonical(terms,accepted.VersionId,reconciliation,outputs.Select(x=>x with {Sha256=new string('a',64)}).ToArray()));
        Assert.Null(StarterPackageEvidence.Canonical(terms with {PackageVersion=null},accepted.VersionId,reconciliation,outputs));
        var row=new WeddingPlannerAuditEvent{Id=StarterPackageEvidence.Id(accepted.VersionId),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action=StarterPackageEvidence.Action,ActorType="OPERATOR",ActorLabel="fixture",Outcome="REPORTED",Detail=canonical};
        var report=Assert.IsType<StarterPackageEvidence.Readback>(StarterPackageEvidence.Read(terms,accepted,reconciliation,row));
        Assert.Equal(6,report.OutputsReported);
        Assert.Equal("HANDOFF_REPORTED",report.Status);
        Assert.Equal(6,report.Outputs.Length);
        var receipt=new WeddingPlannerAuditEvent{Id=StarterPackageEvidence.ReceiptId(report.EvidenceId),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action=StarterPackageEvidence.AcknowledgeAction,ActorType="ADVERTISER",ActorLabel="customer",Outcome="ACKNOWLEDGED",
            Detail=StarterPackageEvidence.ReceiptDetail(report)};
        Assert.Equal("CUSTOMER_RECEIPT_ACKNOWLEDGED",StarterPackageEvidence.ReadReceipt(accepted,report,receipt)!.Status);
        Assert.Null(StarterPackageEvidence.ReadReceipt(accepted with {WorkspaceId=Guid.NewGuid()},report,receipt));
        Assert.Null(StarterPackageEvidence.ReadReceipt(accepted,report with {ManifestSha256=new string('f',64)},receipt));
        receipt.ActorType="OPERATOR";Assert.Null(StarterPackageEvidence.ReadReceipt(accepted,report,receipt));
        Assert.Null(StarterPackageEvidence.Read(terms,accepted,Guid.NewGuid(),row));
        Assert.Null(StarterPackageEvidence.Read(terms,accepted with {AdvertiserId=Guid.NewGuid()},reconciliation,row));
        row.Detail=canonical+" ";Assert.Null(StarterPackageEvidence.Read(terms,accepted,reconciliation,row));
    }
    [Fact]
    public void One_revision_is_bound_to_original_manifest_and_revised_handoff_is_distinct()
    {
        var terms=new StarterServiceOffer.Terms(Guid.NewGuid(),new string('a',64),StarterServiceOffer.CurrentScope,"Terms",14900,"usd",StarterServiceOffer.CurrentPackageVersion);
        var accepted=new StarterServiceOffer.Accepted(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        var rec=Guid.NewGuid();
        var outputs=StarterServiceOffer.Package(terms)!.Outputs.Select((x,i)=>new StarterPackageEvidence.Output(x.Id,new string((char)('a'+i),64))).ToArray();
        var row=new WeddingPlannerAuditEvent{Id=StarterPackageEvidence.Id(accepted.VersionId),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action=StarterPackageEvidence.Action,ActorType="OPERATOR",ActorLabel="staff",Outcome="REPORTED",Detail=StarterPackageEvidence.Canonical(terms,accepted.VersionId,rec,outputs)};
        var original=StarterPackageEvidence.Read(terms,accepted,rec,row)!;
        var rev=new WeddingPlannerAuditEvent{Id=StarterPackageEvidence.RevisionId(accepted.VersionId),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action=StarterPackageEvidence.RevisionAction,ActorType="ADVERTISER",ActorLabel="customer",Outcome="REQUESTED",Detail=StarterPackageEvidence.RevisionDetail(original,"Update headline")};
        Assert.Equal("Update headline",StarterPackageEvidence.ReadRevision(accepted,original,rev)!.Feedback);
        Assert.Null(StarterPackageEvidence.ReadRevision(accepted,original with {ManifestSha256=new string('f',64)},rev));
        Assert.Null(StarterPackageEvidence.ReadRevision(accepted with {AdvertiserId=Guid.NewGuid()},original,rev));
        Assert.Null(StarterPackageEvidence.RevisionDetail(original,new string('x',401)));
        Assert.Null(StarterPackageEvidence.RevisionDetail(original," "));
        outputs[0]=outputs[0] with {Sha256=new string('0',64)};
        row.Id=StarterPackageEvidence.RevisedId(accepted.VersionId);row.Action=StarterPackageEvidence.RevisedAction;
        row.Detail=StarterPackageEvidence.Canonical(terms,accepted.VersionId,rec,outputs);
        Assert.Null(StarterPackageEvidence.Read(terms,accepted,rec,row));
        var revised=StarterPackageEvidence.Read(terms,accepted,rec,row,true)!;
        Assert.NotEqual(original.ManifestSha256,revised.ManifestSha256);
        Assert.NotEqual(StarterPackageEvidence.ReceiptId(original.EvidenceId),StarterPackageEvidence.ReceiptId(revised.EvidenceId));
    }
    [Fact]
    public void Package_evidence_route_requires_existing_staff_gate_and_post()
    {
        const string path="/api/internal/creative-preparation/starter-package-evidence";
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path)));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",new PathString(path),staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",new PathString(path),staffCreativePreparationEnabled:true));
    }
}
