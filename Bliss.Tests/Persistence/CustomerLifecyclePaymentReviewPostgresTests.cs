using System.Security.Claims;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Bliss.Tests.Persistence;

// AGM-015 T11: the staff customer-lifecycle endpoint through the real controller and evidence gatherer on a
// disposable PostgreSQL schema. An accepted Starter order whose payment progress is REVIEW_REQUIRED (two
// reconciliation records) must make the ledger incomplete, flag its advertiser, null every exact figure and
// hold every candidate, even though the offer is attested TEST_OR_FIXTURE. Fictional rows only; no provider,
// Stripe, Factory or payment call is reachable (no paid order exists).
public sealed class CustomerLifecyclePaymentReviewPostgresTests
{
    private static readonly JsonSerializerOptions Web=new(JsonSerializerDefaults.Web);
    private static readonly BlissAuthenticationOptions Auth=new()
    {
        Enabled=true,SupabaseEnabled=true,Authority="https://issuer.example",
        StaffCreativeReadinessRequested=true,StaffCreativePreparationRequested=true,
        ApprovedTestSubjects=["staff"],ApprovedRegistrationOperatorSubjects=["staff"]
    };

    private sealed class FixtureHost:IHostEnvironment
    {
        public string EnvironmentName{get;set;}="Development";
        public string ApplicationName{get;set;}="Bliss.Tests";
        public string ContentRootPath{get;set;}=AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider{get;set;}=new NullFileProvider();
    }

    private static StaffCommercialOpportunityController Staff(BlissDbContext db)
    {
        var controller=new StaffCommercialOpportunityController(db,Auth);
        controller.ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext{
            User=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim("sub","staff"),
                new Claim("roles","bliss.operator",ClaimValueTypes.String,Auth.Authority,Auth.Authority)},"test","name","roles"))}};
        return controller;
    }

    private static JsonElement Body(IActionResult result)=>JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value,Web);

    [CampaignAuthorityPostgresFact]
    public async Task Unresolved_payment_review_makes_the_lifecycle_incomplete_and_holds_every_candidate()
    {
        var connection=Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema="t11_review_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using(var command=new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"",admin))await command.ExecuteNonQueryAsync();
        try
        {
            var options=new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection){SearchPath=schema}.ConnectionString).Options;
            var now=DateTime.UtcNow.AddHours(-1);
            Guid advertiser=Guid.NewGuid(),program=Guid.NewGuid(),opportunity=Guid.NewGuid(),campaign=Guid.NewGuid(),workspace=Guid.NewGuid();
            const string customer="t11-fixture-customer",name="Fictional T11 bakery launch",brief="Fictional brief: neighborhood awareness.";
            var digest=StaffCreativePreparationController.CampaignDigest(campaign,name,brief);
            var detail=StarterServiceOffer.Serialize(new StarterServiceOffer.Terms(campaign,digest,StarterServiceOffer.CurrentScope,
                "Fictional fixture terms.",14900,"usd",StarterServiceOffer.CurrentPackageVersion));
            var offerId=StarterServiceOffer.OfferId(campaign,digest);
            var acceptance=new WeddingPlannerAuditEvent{Id=StarterServiceOffer.AcceptanceId(offerId),AdvertiserId=advertiser,WorkspaceId=workspace,
                Action=StarterServiceOffer.AcceptAction,ActorType="ADVERTISER",ActorLabel=customer,Outcome="ACCEPTED",
                Detail=ControlledAiService.Hash(detail),OccurredAt=now.AddMinutes(2)};
            var binding=new StarterOfferProvenance.Binding(offerId,campaign,advertiser,workspace);
            await using(var db=new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.Add(new Advertiser{Id=advertiser,Name="Fictional T11 Bakery",CountryCode="PH",CreatedAt=now});
                db.Add(new AdvertiserProgram{Id=program,AdvertiserId=advertiser,Name="Draft",ExternalProgramId="alpha:customer-campaign-draft:v1",Status="DRAFT"});
                db.Add(new AdvertiserOpportunity{Id=opportunity,AdvertiserProgramId=program,Name=name,Description=brief,Status="DRAFT",AuthorityStatus="UNVERIFIED",
                    MarketCountryCode="PH",Language="en"});
                db.Add(new Campaign{Id=campaign,AdvertiserOpportunityId=opportunity,Name=name,Status="DRAFT",AuthorityStatus="UNVERIFIED",CreatedAt=now});
                db.Add(new WeddingPlannerWorkspace{Id=workspace,AdvertiserId=advertiser,IsPrimary=true,Status="ACTIVE",SourceSystem="T11_TEST",
                    IdempotencyKey="t11-"+workspace.ToString("N"),CreatedAt=now,UpdatedAt=now});
                db.Add(new AdvertiserAccountMembership{Id=Guid.NewGuid(),Subject=customer,AdvertiserId=advertiser,Status="ACTIVE",CreatedAt=now});
                db.Add(new AdvertiserRegistrationReceipt{Id=Guid.NewGuid(),RequestKey=Guid.NewGuid(),Subject=customer,AdvertiserId=advertiser,
                    RequestSha256=new string('0',64),PrivacyNoticeVersion=AdvertiserRegistrationController.PrivacyNoticeVersion,
                    TermsVersion=AdvertiserRegistrationController.TermsVersion,ProcessingConsent=true,TermsAccepted=true,CreatedAt=now});
                db.Add(new WeddingPlannerAuditEvent{Id=offerId,AdvertiserId=advertiser,WorkspaceId=workspace,Action=StarterServiceOffer.OfferAction,
                    ActorType="OPERATOR",ActorLabel="staff",Outcome="OFFERED",Detail=detail,OccurredAt=now.AddMinutes(1)});
                db.Add(acceptance);
                db.Add(new WeddingPlannerAuditEvent{Id=StarterOfferProvenance.Id(offerId),AdvertiserId=advertiser,WorkspaceId=workspace,
                    Action=StarterOfferProvenance.Action,ActorType="OPERATOR",ActorLabel="staff",Outcome=StarterOfferProvenance.Test,
                    Detail=StarterOfferProvenance.Detail(binding,StarterOfferProvenance.TestSubjectBasis,new string('a',64)),OccurredAt=now.AddMinutes(3)});
                await db.SaveChangesAsync();
            }

            async Task<JsonElement> Read()
            {
                await using var db=new BlissDbContext(options);
                return Body(await Staff(db).Orders(new FixtureHost(),default,"customer-lifecycle"));
            }

            // Control: an accepted, unpaid TEST_OR_FIXTURE offer with no payment review is excluded and the ledger is complete.
            var before=await Read();
            Assert.Equal(StarterCustomerLifecycle.Schema,before.GetProperty("schema").GetString());
            Assert.Equal("COMPLETE",before.GetProperty("completeness").GetString());
            Assert.Equal(0,before.GetProperty("advertisers").GetArrayLength());
            Assert.Equal(0,before.GetProperty("totals").GetProperty("paying_advertisers").GetInt32());

            // Two reconciliation records for the order: recorded payment progress becomes REVIEW_REQUIRED.
            await using(var db=new BlissDbContext(options))
            {
                for(var i=0;i<2;i++)db.Add(new WeddingPlannerAuditEvent{Id=Guid.NewGuid(),AdvertiserId=advertiser,WorkspaceId=workspace,
                    Action=AdvertiserOperatorReviewController.StarterReconciliationAction,ActorType="OPERATOR",ActorLabel="staff",Outcome="RECONCILED",
                    RequestId="evt_fixture_"+i,Detail="quote:"+offerId.ToString("N")+":"+campaign.ToString("N")+":"+new string((char)('a'+i),64),
                    OccurredAt=now.AddMinutes(10+i)});
                await db.SaveChangesAsync();
            }
            await using(var db=new BlissDbContext(options))
            {
                var accepted=await StarterServiceOffer.CurrentAccepted(db,campaign,offerId,default);
                Assert.NotNull(accepted);
                Assert.Equal("REVIEW_REQUIRED",(await StarterServiceOffer.OrderProgressReference(db,accepted!,campaign,default)).Milestone);
            }

            var after=await Read();
            Assert.Equal("INCOMPLETE_REVIEW_REQUIRED",after.GetProperty("completeness").GetString());
            var totals=after.GetProperty("totals");
            foreach(var k in new[]{"paying_advertisers","repeat_one_time_orders","historical_gross_usd_cents","eligible_for_human_review"})
                Assert.Equal(JsonValueKind.Null,totals.GetProperty(k).ValueKind);
            var row=Assert.Single(after.GetProperty("advertisers").EnumerateArray());
            Assert.Equal(advertiser,row.GetProperty("advertiserId").GetGuid());
            Assert.Contains("PAYMENT_REVIEW_REQUIRED",row.GetProperty("reasons").EnumerateArray().Select(x=>x.GetString()));
            Assert.Equal(StarterCustomerLifecycle.Suppressed,row.GetProperty("repeatEligibility").GetString());
            Assert.Equal(0,row.GetProperty("heldCandidates").GetArrayLength());
            foreach(var k in new[]{"paidOrders","completedOrders","openOrders","historicalGrossCents","validatedClosures","profitability",
                "currentContributionCents","nonPositiveCompletedOrders","firstPaymentReceiptUtc"})
                Assert.Equal(JsonValueKind.Null,row.GetProperty(k).ValueKind);
            var sp=after.GetProperty("sustainable_profitability");
            Assert.Equal(JsonValueKind.Null,sp.GetProperty("completed_orders").ValueKind);
            Assert.Equal(JsonValueKind.Null,sp.GetProperty("current_contribution_usd_cents").ValueKind);
            Assert.Equal(JsonValueKind.Null,after.GetProperty("retention").GetProperty("repeat_interval_days").ValueKind);
        }
        finally
        {
            await using var command=new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE",admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
