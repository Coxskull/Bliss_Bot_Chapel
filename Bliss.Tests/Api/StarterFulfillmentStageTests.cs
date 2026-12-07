using Bliss.Api.Operations;

namespace Bliss.Tests.Api;

public sealed class StarterFulfillmentStageTests
{
    private static StarterFulfillmentStage.Evidence E(bool accepted=false,string milestone="AWAITING_ACCEPTANCE",bool original=false,
        bool revision=false,bool revised=false,bool ack=false,bool approved=false)=>new(accepted,milestone,original,revision,revised,ack,approved);
    private static string Code(StarterFulfillmentStage.Evidence e)=>StarterFulfillmentStage.Derive(e).Code;

    [Fact]
    public void Canonical_path_walks_every_stage_in_order_with_the_right_next_actor()
    {
        var path=new[]
        {
            (E(),"AWAITING_ACCEPTANCE","CUSTOMER"),
            (E(true,"AWAITING_PAYMENT_INSTRUCTIONS"),"AWAITING_PAYMENT_INSTRUCTIONS","ALPHA"),
            (E(true,"PAYMENT_INSTRUCTIONS_RECORDED"),"AWAITING_PAYMENT","CUSTOMER"),
            (E(true,"RECONCILIATION_RECORDED"),"IN_PRODUCTION","ALPHA"),
            (E(true,"RECONCILIATION_RECORDED",true),"PACKAGE_READY_FOR_REVIEW","CUSTOMER"),
            (E(true,"RECONCILIATION_RECORDED",true,ack:true),"AWAITING_FINAL_APPROVAL","CUSTOMER"),
            (E(true,"RECONCILIATION_RECORDED",true,ack:true,approved:true),"COMPLETED","NONE")
        };
        foreach(var (evidence,code,actor) in path)
        {
            var stage=StarterFulfillmentStage.Derive(evidence);
            Assert.Equal(code,stage.Code);Assert.Equal(actor,stage.NextActor);Assert.False(string.IsNullOrWhiteSpace(stage.NextStep));
        }
    }

    [Fact]
    public void Held_render_exception_shows_customer_safe_production_review_until_a_package_exists()
    {
        var held=StarterFulfillmentStage.Derive(E(true,"RECONCILIATION_RECORDED")with{ProductionExceptionHeld=true});
        Assert.Equal("PRODUCTION_REVIEW",held.Code);Assert.Equal("ALPHA",held.NextActor);
        foreach(var word in new[]{"INTERRUPT","STOP","QA","FAILED","retry","recovery"})
            Assert.DoesNotContain(word,held.NextStep,StringComparison.OrdinalIgnoreCase);
        Assert.Equal("PACKAGE_READY_FOR_REVIEW",Code(E(true,"RECONCILIATION_RECORDED",true)with{ProductionExceptionHeld=true}));
        Assert.Equal("REVIEW_REQUIRED",Code(E(true,"PAYMENT_INSTRUCTIONS_RECORDED")with{ProductionExceptionHeld=true}));
    }

    [Fact]
    public void Included_revision_branch_returns_to_review_once_and_then_approval()
    {
        Assert.Equal("REVISION_IN_PROGRESS",Code(E(true,"RECONCILIATION_RECORDED",true,revision:true)));
        Assert.Equal("PACKAGE_READY_FOR_REVIEW",Code(E(true,"RECONCILIATION_RECORDED",true,revision:true,revised:true)));
        var approval=StarterFulfillmentStage.Derive(E(true,"RECONCILIATION_RECORDED",true,revision:true,revised:true,ack:true));
        Assert.Equal("AWAITING_FINAL_APPROVAL",approval.Code);Assert.DoesNotContain("request your included revision",approval.NextStep);
        Assert.Equal("COMPLETED",Code(E(true,"RECONCILIATION_RECORDED",true,revision:true,revised:true,ack:true,approved:true)));
    }

    [Theory]
    [InlineData("package_without_payment")]
    [InlineData("package_without_acceptance")]
    [InlineData("milestone_without_acceptance")]
    [InlineData("revised_without_request")]
    [InlineData("revision_without_original")]
    [InlineData("approval_without_ack")]
    [InlineData("ack_without_package")]
    [InlineData("ack_while_revision_pending")]
    [InlineData("payment_review")]
    [InlineData("unknown_milestone")]
    public void Contradictory_or_out_of_order_evidence_is_review_required_never_advanced(string fault)
    {
        var evidence=fault switch
        {
            "package_without_payment"=>E(true,"PAYMENT_INSTRUCTIONS_RECORDED",true),
            "package_without_acceptance"=>E(false,"AWAITING_ACCEPTANCE",true),
            "milestone_without_acceptance"=>E(false,"RECONCILIATION_RECORDED"),
            "revised_without_request"=>E(true,"RECONCILIATION_RECORDED",true,revised:true),
            "revision_without_original"=>E(true,"RECONCILIATION_RECORDED",revision:true),
            "approval_without_ack"=>E(true,"RECONCILIATION_RECORDED",true,approved:true),
            "ack_without_package"=>E(true,"RECONCILIATION_RECORDED",ack:true),
            "ack_while_revision_pending"=>E(true,"RECONCILIATION_RECORDED",true,revision:true,ack:true),
            "payment_review"=>E(true,"REVIEW_REQUIRED"),
            _=>E(true,"SOMETHING_ELSE")
        };
        var stage=StarterFulfillmentStage.Derive(evidence);
        Assert.Equal("REVIEW_REQUIRED",stage.Code);Assert.Equal("ALPHA",stage.NextActor);
    }

    [Fact]
    public void Every_evidence_combination_maps_to_a_known_stage_and_adding_path_evidence_never_moves_backward()
    {
        string[] milestones=["AWAITING_ACCEPTANCE","AWAITING_PAYMENT_INSTRUCTIONS","PAYMENT_INSTRUCTIONS_RECORDED","RECONCILIATION_RECORDED","REVIEW_REQUIRED"];
        var order=StarterFulfillmentStage.Codes.Take(9).ToList(); // excludes REVIEW_REQUIRED
        var seen=new HashSet<string>();
        foreach(var m in milestones)for(var bits=0;bits<128;bits++)
        {
            bool B(int i)=>(bits&(1<<i))!=0;
            var e=new StarterFulfillmentStage.Evidence(B(0),m,B(1),B(2),B(3),B(4),B(5),B(6));
            var code=Code(e);seen.Add(code);
            Assert.Contains(code,StarterFulfillmentStage.Codes);
            if(code=="REVIEW_REQUIRED"||code=="COMPLETED")continue;
            // Adding the next fact on the main path never yields an earlier non-review stage.
            foreach(var next in new[]{e with{OriginalPackage=true},e with{Acknowledged=true},e with{Approved=true}})
            {
                var after=Code(next);
                if(after!="REVIEW_REQUIRED")Assert.True(order.IndexOf(after)>=order.IndexOf(code)||code=="REVISION_IN_PROGRESS",$"{code} -> {after}");
            }
        }
        Assert.Equal(StarterFulfillmentStage.Codes.Length,seen.Count);
    }
}
