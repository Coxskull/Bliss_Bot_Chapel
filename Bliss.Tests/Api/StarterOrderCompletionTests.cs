using Bliss.Api.Operations;
using Bliss.Api.Runtime;
using Bliss.Domain.Entities;
using Microsoft.AspNetCore.Http;
namespace Bliss.Tests.Api;
public sealed class StarterOrderCompletionTests
{
    [Fact]
    public void Final_approval_and_cost_snapshot_are_bound_to_exact_order()
    {
        var accepted=new StarterServiceOffer.Accepted(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        var handoff=new StarterPackageEvidence.Readback(Guid.NewGuid(),new string('a',64),"HANDOFF_REPORTED",6,[]);
        var receipt=new StarterPackageEvidence.Receipt(Guid.NewGuid(),handoff.EvidenceId,handoff.ManifestSha256,"CUSTOMER_RECEIPT_ACKNOWLEDGED");
        var row=new WeddingPlannerAuditEvent{Id=StarterOrderCompletion.ApprovalId(accepted.VersionId),AdvertiserId=accepted.AdvertiserId,
            WorkspaceId=accepted.WorkspaceId,Action=StarterOrderCompletion.ApprovalAction,ActorType="ADVERTISER",ActorLabel="customer",Outcome="APPROVED",
            Detail=StarterOrderCompletion.ApprovalDetail(handoff,receipt)};
        var approval=Assert.IsType<StarterOrderCompletion.Approval>(StarterOrderCompletion.ReadApproval(accepted,handoff,receipt,row));
        Assert.Null(StarterOrderCompletion.ReadApproval(accepted,handoff with {ManifestSha256=new string('b',64)},receipt,row));
        Assert.Null(StarterOrderCompletion.ReadApproval(accepted with {WorkspaceId=Guid.NewGuid()},handoff,receipt,row));
        var costs=new StarterOrderCompletion.Costs(1000,3000,1000,500,200,500,1000);
        var rec=Guid.NewGuid();
        var detail=StarterOrderCompletion.Canonical(accepted,rec,approval,costs,"private-fixture");
        Assert.NotNull(detail);
        Assert.Null(StarterOrderCompletion.Canonical(accepted,rec,approval,costs with {RefundCents=14901},"private-fixture"));
        Assert.Null(StarterOrderCompletion.Canonical(accepted,rec,approval,costs with {LaborCents=-1},"private-fixture"));
        row.Id=StarterOrderCompletion.ClosureId(accepted.VersionId);row.Action=StarterOrderCompletion.ClosureAction;
        row.ActorType="OPERATOR";row.ActorLabel="staff";row.Outcome="REPORTED";row.Detail=detail;
        var closure=Assert.IsType<StarterOrderCompletion.Closure>(StarterOrderCompletion.ReadClosure(accepted,rec,approval,row));
        Assert.Equal(7700L,closure.ContributionCents);
        Assert.Equal("CLOSURE_REPORTED_NOT_LEDGER_POSTED",closure.Status);
        Assert.Null(StarterOrderCompletion.ReadClosure(accepted,Guid.NewGuid(),approval,row));
        var legacy=StarterOrderCompletion.ReadSnapshot(accepted,rec,approval,row)!;
        Assert.Null(legacy.CountryCode);
        Assert.DoesNotContain("countryCode",detail!);
        Assert.Null(StarterOrderCompletion.Canonical(accepted,rec,approval,costs,"fixture","ID"));
        row.Detail=StarterOrderCompletion.Canonical(accepted,rec,approval,costs,"fixture","CO");
        var attributed=StarterOrderCompletion.ReadSnapshot(accepted,rec,approval,row)!;
        Assert.Equal("CO",attributed.CountryCode);
        var totals=StarterOrderCompletion.Aggregate([legacy,attributed]);
        Assert.Equal(9,totals.Length);
        Assert.Equal(1,totals.Single(x=>x.CountryCode=="CO").ClosedOrderSnapshots);
        Assert.Equal(7700L,totals.Single(x=>x.CountryCode=="CO").ContributionCents);
        Assert.Equal(1,totals.Single(x=>x.CountryCode=="UNATTRIBUTED").ClosedOrderSnapshots);
        Assert.Equal(0,totals.Single(x=>x.CountryCode=="RO").ClosedOrderSnapshots);
    }
    [Fact]
    public void Closure_route_requires_staff_gate_and_post()
    {
        var path=new PathString("/api/internal/creative-preparation/starter-order-closure");
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("POST",path));
        Assert.True(PublicAdvertiserRegistrationGate.IsAllowed("POST",path,staffCreativePreparationEnabled:true));
        Assert.False(PublicAdvertiserRegistrationGate.IsAllowed("GET",path,staffCreativePreparationEnabled:true));
    }
}
