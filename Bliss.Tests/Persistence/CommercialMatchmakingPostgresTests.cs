using Microsoft.Extensions.Configuration;
using System.Security.Claims;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Api.Operations;
using Bliss.Api.Security;
using Bliss.Domain.Entities;
using Bliss.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Bliss.Tests.Persistence;

// C06-B: what GET /api/internal/commercial-opportunities offers must be exactly
// what the sponsored and fleet proposal POSTs accept, on real PostgreSQL
// translation. Disposable schema only; no hosted database, payment or delivery.
public sealed class CommercialMatchmakingPostgresTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly BlissAuthenticationOptions Auth = new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
        StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
        ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
    };

    private sealed class Fixture
    {
        public DateTime Now = DateTime.UtcNow.AddHours(-1);
        public readonly List<object> Rows = [];
        public Guid Advertiser = Guid.NewGuid(), Program = Guid.NewGuid(), Opportunity = Guid.NewGuid(), Rule = Guid.NewGuid(),
            PricingModel = Guid.NewGuid(), PricingRule = Guid.NewGuid(), Market = Guid.NewGuid(), Workspace = Guid.NewGuid();
        private int key;
        public string Key() => "c06b-" + (++key);

        public Fixture()
        {
            Rows.Add(new Advertiser { Id = Advertiser, Name = "C06B Advertiser", CountryCode = "PH", CreatedAt = Now });
            Rows.Add(new AdvertiserProgram { Id = Program, AdvertiserId = Advertiser, Name = "C06B Program", Status = "ACTIVE" });
            Rows.Add(new AdvertiserOpportunity { Id = Opportunity, AdvertiserProgramId = Program, Name = "C06B Opportunity",
                MarketCountryCode = "PH", Language = "en", Status = "ACTIVE", AuthorityStatus = "VERIFIED" });
            Rows.Add(new RuleVersion { Id = Rule, Version = "c06b-" + Rule.ToString("N"), Name = "C06B rules", IsActive = true, CreatedAt = Now });
            Rows.Add(new PricingModel { Id = PricingModel, Code = "C06B-" + PricingModel.ToString("N")[..12], Name = "Fixed placement", IsActive = true });
            Rows.Add(new PricingRuleVersion { Id = PricingRule, Version = "c06b-" + PricingRule.ToString("N"), Name = "C06B pricing",
                DocumentJson = "{}", IsActive = true, CreatedAt = Now });
            Rows.Add(new GeographicMarket { Id = Market, CountryCode = "PH", CityName = "Manila", MarketCode = "C06B-" + Market.ToString("N"),
                CurrencyCode = "USD", IsActive = true, CreatedAt = Now });
            Rows.Add(new WeddingPlannerWorkspace { Id = Workspace, AdvertiserId = Advertiser, IsPrimary = true, Status = "ACTIVE",
                SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now, UpdatedAt = Now });
        }

        public sealed record Member(Guid Id, Guid Match, Guid Content, Guid Slot, Guid OtherContent);

        public Member AddCreator(string name, string reviewDecision = "APPROVE")
        {
            var creator = Guid.NewGuid(); var match = Guid.NewGuid(); var content = Guid.NewGuid(); var other = Guid.NewGuid();
            var slot = Guid.NewGuid(); var evaluation = Guid.NewGuid();
            var approved = reviewDecision == "APPROVE";
            Rows.Add(new Bliss.Domain.Entities.Creator { Id = creator, Name = name, CountryCode = "PH", PrimaryLanguage = "en",
                AuthorityStatus = "VERIFIED", CreatedAt = Now, UpdatedAt = Now });
            Rows.Add(new ContentItem { Id = content, CreatorId = creator, ContentType = "VIDEO", Title = name + " episode", CreatedAt = Now });
            Rows.Add(new ContentItem { Id = other, CreatorId = creator, ContentType = "VIDEO", Title = name + " other", CreatedAt = Now });
            Rows.Add(new AdInventorySlot { Id = slot, ContentItemId = content, SlotType = "MID_ROLL", DurationSeconds = 30, IsAvailable = true });
            Rows.Add(new BlissMatch { Id = match, CreatorId = creator, AdvertiserOpportunityId = Opportunity, RuleVersionId = Rule,
                Status = approved ? "APPROVED" : "REJECTED", OverallScore = 90, ConfidenceScore = 80, CreatedAt = Now });
            Rows.Add(new MatchEvaluationRun { Id = evaluation, BlissMatchId = match, CreatorId = creator, RuleVersionId = Rule,
                AlgorithmVersion = "c06b", StartedAt = Now, CompletedAt = Now.AddMinutes(1), Status = "COMPLETED", MatchStatus = "APPROVED" });
            Rows.Add(new MatchReviewDecision { Id = Guid.NewGuid(), BlissMatchId = match, CreatorId = creator, MatchEvaluationRunId = evaluation,
                SourceSystem = "C06B_TEST", IdempotencyKey = Key(), ReviewerLabel = "staff", Decision = reviewDecision,
                ResultingMatchStatus = approved ? "APPROVED" : "REJECTED", Rationale = "fixture", Status = "COMPLETED",
                StartedAt = Now.AddMinutes(2), CompletedAt = Now.AddMinutes(3), InputSnapshot = "{}" });
            return new(creator, match, content, slot, other);
        }

        public Guid Rate(Member c, Guid? contentItem = null, Guid? slot = null)
        {
            var id = Guid.NewGuid();
            Rows.Add(new RateRecommendation { Id = id, CreatorId = c.Id, ContentItemId = contentItem ?? c.Content, AdInventorySlotId = slot ?? c.Slot,
                AdvertiserOpportunityId = Opportunity, BlissMatchId = c.Match, GeographicMarketId = Market, PricingModelId = PricingModel,
                PricingRuleVersionId = PricingRule, CurrencyCode = "USD", RangeLow = 100, RangeTarget = 149, RangeHigh = 200,
                ConfidenceLevel = "MEDIUM", InputSnapshotJson = "{}", SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now });
            return id;
        }

        // Builds an APPROVED quote. versions: amount per line for each version;
        // approvals: (version index, decision) in chronological order.
        public (Guid Quote, Guid[] Versions) Quote(Guid[] rates, decimal[] lineAmounts, decimal? total = null, int versionCount = 1,
            (int Version, string Decision)[]? approvals = null)
        {
            var quote = Guid.NewGuid(); var versions = new Guid[versionCount];
            Rows.Add(new Quote { Id = quote, AdvertiserOpportunityId = Opportunity, CurrencyCode = "USD", Status = "APPROVED",
                CurrentVersionNumber = versionCount, RequestedBy = "staff", SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now, UpdatedAt = Now });
            for (var n = 0; n < versionCount; n++)
            {
                versions[n] = Guid.NewGuid();
                var sum = total ?? lineAmounts.Sum();
                Rows.Add(new QuoteVersion { Id = versions[n], QuoteId = quote, ParentVersionId = n == 0 ? null : versions[n - 1], VersionNumber = n + 1,
                    CurrencyCode = "USD", SubtotalAmount = sum, TotalAmount = sum, RevisionReason = "fixture", CreatedBy = "staff",
                    SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now.AddMinutes(10 + n) });
                for (var i = 0; i < rates.Length; i++)
                    Rows.Add(new QuoteLineItem { Id = Guid.NewGuid(), QuoteVersionId = versions[n], RateRecommendationId = rates[i], SortOrder = i,
                        Description = "Placement", Quantity = 1, UnitAmount = lineAmounts[i], LineAmount = lineAmounts[i], CurrencyCode = "USD",
                        RecommendationLow = 100, RecommendationTarget = 149, RecommendationHigh = 200 });
            }
            var minute = 30;
            foreach (var (version, decision) in approvals ?? new[] { (0, "APPROVED") })
                Rows.Add(new QuoteApprovalDecision { Id = Guid.NewGuid(), QuoteId = quote, QuoteVersionId = versions[version], Decision = decision,
                    ReviewerLabel = "staff", Rationale = "fixture", SourceSystem = "C06B_TEST", IdempotencyKey = Key(), CreatedAt = Now.AddMinutes(minute++) });
            return (quote, versions);
        }
    }

    private static T Staff<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "staff"),
                new Claim("roles", "bliss.operator", ClaimValueTypes.String, Auth.Authority, Auth.Authority) }, "test", "name", "roles"))
        }};
        return controller;
    }

    private static JsonElement Body(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static HashSet<Guid> Ids(JsonElement body, string property) =>
        body.GetProperty(property).EnumerateArray().Select(x => x.GetProperty("quoteId").GetGuid()).ToHashSet();

    [CampaignAuthorityPostgresFact]
    public async Task Offered_quotes_are_exactly_the_quotes_the_proposal_posts_accept()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "c06b_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var f = new Fixture();
            var a = f.AddCreator("Creator A"); var b = f.AddCreator("Creator B"); var c = f.AddCreator("Creator C");
            var rejected = f.AddCreator("Creator R", "REJECT");
            var rateA = f.Rate(a); var rateB = f.Rate(b); var rateC = f.Rate(c); var rateR = f.Rate(rejected);
            var rateAWrongContent = f.Rate(a, contentItem: a.OtherContent);
            // Second slot for creator A to build a duplicate-creator package.
            var slotA2 = Guid.NewGuid();
            f.Rows.Add(new AdInventorySlot { Id = slotA2, ContentItemId = a.Content, SlotType = "POST_ROLL", DurationSeconds = 15, IsAvailable = true });
            var rateA2 = f.Rate(a, slot: slotA2);

            var valid = f.Quote([rateA], [149m]);
            var obsolete = f.Quote([rateA], [149m], versionCount: 2);                                 // v2 current, only v1 approved
            var latestRejected = f.Quote([rateA], [149m], approvals: [(0, "APPROVED"), (0, "REJECTED")]);
            var wrongContent = f.Quote([rateAWrongContent], [149m]);
            var fleet = f.Quote([rateA, rateB], [149m, 149m]);
            var fleetThree = f.Quote([rateA, rateB, rateC], [149m, 149m, 149m]);
            var fleetDuplicateCreator = f.Quote([rateA, rateA2], [149m, 149m]);
            var fleetUnreconciled = f.Quote([rateA, rateB], [149m, 149m], total: 300m);
            var fleetRejectedPlacement = f.Quote([rateA, rateR], [149m, 149m]);
            var fleetStaleApproval = f.Quote([rateA, rateB], [149m, 149m], approvals: [(0, "APPROVED"), (0, "REJECTED")]);

            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(f.Rows);
                await db.SaveChangesAsync();
            }

            JsonElement read;
            await using (var db = new BlissDbContext(options))
                read = Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Read(null, a.Match, 1, default));
            Assert.Equal(f.Workspace, read.GetProperty("workspaceId").GetGuid());
            Assert.True(Ids(read, "quoteOptions").SetEquals(new[] { valid.Quote }));
            Assert.True(Ids(read, "fleetQuoteOptions").SetEquals(new[] { fleet.Quote, fleetThree.Quote }));
            var models = read.GetProperty("items")[0].GetProperty("models");
            Assert.Equal("PROPOSAL_RESEARCH_CANDIDATE", models[1].GetProperty("status").GetString());
            Assert.Equal("EVIDENCE_REQUIRED", models[4].GetProperty("status").GetString());

            async Task<IActionResult> Sponsored(Guid quote)
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffCommercialProposalController(db, Auth)).Prepare(new(a.Match, quote, f.Workspace,
                    "SPONSORED_PARTNERSHIP", "One mid-roll placement in Manila", Hash, true), default);
            }
            async Task<IActionResult> Fleet((Guid Quote, Guid[] Versions) quote, string scope = "Two-creator Manila package")
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffFleetProposalController(db, Auth)).Prepare(new(a.Match, quote.Quote, quote.Versions[^1],
                    f.Workspace, scope, Hash, Hash, true), default);
            }

            // Task 7: options and proposal POSTs follow the canonical effective availability of creator A's slot. Held for
            // another offer, unreadable (generation gap) and exhausted (50 generations) all exclude it; an expired hold does not.
            async Task Ledger(string mode)
            {
                await using var db = new BlissDbContext(options);
                db.WeddingPlannerAuditEvents.RemoveRange(db.WeddingPlannerAuditEvents.Where(x => x.Action == CommercialPlacementOffer.HoldAction
                    || x.Action == InventoryHoldLedger.ReleaseAction));
                var t = DateTime.UtcNow; t = DateTime.SpecifyKind(new DateTime(t.Ticks - t.Ticks % 10), DateTimeKind.Utc);
                var holder = Guid.NewGuid();
                void Hold(int generation, DateTime heldAt)
                {
                    var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, holder, a.Slot, generation, heldAt, heldAt + CommercialPlacementOffer.HoldDuration);
                    db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = CommercialPlacementOffer.HoldId(a.Slot, generation), AdvertiserId = f.Advertiser,
                        WorkspaceId = f.Workspace, Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "fixture", Outcome = "HELD",
                        RequestId = a.Slot.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h), OccurredAt = heldAt });
                }
                switch (mode)
                {
                    case "HELD": Hold(0, t.AddHours(-1)); break;
                    case "EXPIRED": Hold(0, t.AddHours(-80)); break;
                    case "RELEASED":
                        Hold(0, t.AddHours(-2));
                        var released = t.AddHours(-1);
                        var r = new InventoryHoldLedger.Release(InventoryHoldLedger.ReleaseSchema, CommercialPlacementOffer.HoldId(a.Slot, 0), holder, a.Slot, 0,
                            released, "OPERATOR_CORRECTION");
                        db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = InventoryHoldLedger.ReleaseId(a.Slot, 0), AdvertiserId = f.Advertiser,
                            WorkspaceId = f.Workspace, Action = InventoryHoldLedger.ReleaseAction, ActorType = "OPERATOR", ActorLabel = "staff", Outcome = "RELEASED",
                            RequestId = a.Slot.ToString("N"), Detail = InventoryHoldLedger.ReleaseDetail(r), OccurredAt = released });
                        break;
                    case "INVALID": Hold(1, t.AddHours(-80)); break;
                    case "EXHAUSTED":
                        for (var g = 0; g < CommercialPlacementOffer.MaxHoldGenerations; g++) Hold(g, t.AddHours(-73 * (CommercialPlacementOffer.MaxHoldGenerations - g) - 1));
                        break;
                }
                await db.SaveChangesAsync();
            }
            async Task<JsonElement> Options()
            {
                await using var db = new BlissDbContext(options);
                return Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Read(null, a.Match, 1, default));
            }
            async Task<HashSet<Guid>> FleetCandidateSlots()
            {
                await using var db = new BlissDbContext(options);
                return Body(await Staff(new StaffFleetQuoteController(db, new QuoteService(db), Auth)).Read(f.Opportunity, f.Workspace, default))
                    .GetProperty("items").EnumerateArray().Select(x => x.GetProperty("inventorySlotId").GetGuid()).ToHashSet();
            }
            async Task<IActionResult> FleetQuote(params Guid[] rates)
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffFleetQuoteController(db, new QuoteService(db), Auth)).Create(new(f.Opportunity, f.Workspace, rates, Hash, true), default);
            }
            foreach (var (mode, state) in new[] { ("HELD", InventoryHoldLedger.State.Held), ("INVALID", InventoryHoldLedger.State.Invalid),
                ("EXHAUSTED", InventoryHoldLedger.State.Exhausted) })
            {
                await Ledger(mode);
                await using (var db = new BlissDbContext(options))
                    Assert.Equal(state, (await CommercialPlacementOffer.Ledger(db, a.Slot, DateTime.UtcNow, default)).State);
                var blocked = await Options();
                Assert.Empty(Ids(blocked, "quoteOptions"));
                Assert.Empty(Ids(blocked, "fleetQuoteOptions"));
                Assert.DoesNotContain(a.Slot, await FleetCandidateSlots());
                Assert.Contains(b.Slot, await FleetCandidateSlots());
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Sponsored(valid.Quote)).StatusCode);
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Fleet(fleet)).StatusCode);
                // Exact slot, not creator: creator A still has another available slot (slotA2), which stays a candidate,
                // while the held quoted slot never appears and cannot generate a fleet quote.
                Assert.Contains(slotA2, await FleetCandidateSlots());
                var refused = Assert.IsType<ConflictObjectResult>(await FleetQuote(rateA, rateB));
                Assert.Contains("inventory unavailable", JsonSerializer.Serialize(refused.Value, Web), StringComparison.Ordinal);
            }
            foreach (var mode in new[] { "EXPIRED", "RELEASED" })
            {
                await Ledger(mode);
                await using (var db = new BlissDbContext(options))
                    Assert.Equal(InventoryHoldLedger.State.Free, (await CommercialPlacementOffer.Ledger(db, a.Slot, DateTime.UtcNow, default)).State);
                var reopened = await Options();
                Assert.True(Ids(reopened, "quoteOptions").SetEquals(new[] { valid.Quote }));
                Assert.True(Ids(reopened, "fleetQuoteOptions").SetEquals(new[] { fleet.Quote, fleetThree.Quote }));
                Assert.Contains(a.Slot, await FleetCandidateSlots());
            }
            // Released: the quoted slot can be quoted again (draft only; approval is a separate reviewer step).
            Assert.Equal("DRAFT", Body(await FleetQuote(rateA, rateB)).GetProperty("status").GetString());
            await Ledger("NONE");

            // Every offered quote produces a held proposal on the same fixture.
            var sponsored = Body(await Sponsored(valid.Quote));
            Assert.Equal("DRAFT_HELD", sponsored.GetProperty("status").GetString());
            Assert.False(sponsored.GetProperty("paymentAuthorized").GetBoolean());
            Assert.Equal("NOT_SENT", sponsored.GetProperty("delivery").GetString());
            Assert.True(Body(await Sponsored(valid.Quote)).GetProperty("replay").GetBoolean());
            var fleetDraft = Body(await Fleet(fleet));
            Assert.Equal("DRAFT_HELD", fleetDraft.GetProperty("status").GetString());

            // Every excluded quote is refused by its POST, so nothing offered is a dead end
            // and nothing refused was offered.
            foreach (var excluded in new[] { fleetDuplicateCreator, fleetUnreconciled, fleetRejectedPlacement, fleetStaleApproval })
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Fleet(excluded)).StatusCode);
            foreach (var excluded in new[] { obsolete.Quote, latestRejected.Quote, wrongContent.Quote })
                Assert.Equal(409, Assert.IsAssignableFrom<IStatusCodeActionResult>(await Sponsored(excluded)).StatusCode);

            // An oversized fleet draft is refused explicitly, not as a database length failure.
            // Three placements with a full 500-character scope serialize past 2000 characters.
            var tooLong = Assert.IsType<ConflictObjectResult>(await Fleet(fleetThree, new string('x', 500)));
            Assert.Contains("FLEET_DRAFT_EXCEEDS_AUDIT_RECORD_LIMIT", JsonSerializer.Serialize(tooLong.Value, Web),
                StringComparison.Ordinal);

            await using (var verify = new BlissDbContext(options))
            {
                var held = await verify.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.WorkspaceId == f.Workspace).ToListAsync();
                Assert.Equal(2, held.Count);
                Assert.All(held, x => Assert.Equal("DRAFT_HELD", x.Outcome));
                Assert.Contains(held, x => x.Action == CommercialProposalDraft.Action);
                Assert.Contains(held, x => x.Action == FleetProposalDraft.Action);
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static readonly BlissAuthenticationOptions CustomerAuth = new()
    {
        Enabled = true, SupabaseEnabled = true, Authority = "https://issuer.example",
        StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
        AdvertiserSelfServiceRequested = true, AdvertiserMembershipSelfServiceRequested = true, AdvertiserCampaignDraftsRequested = true,
        ApprovedTestSubjects = ["staff"], ApprovedRegistrationOperatorSubjects = ["staff"]
    };

    private static T Customer<T>(T controller, string subject) where T : ControllerBase
    {
        var issuer = CustomerAuth.Authority;
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", subject),
                new Claim("email_verified", "true"),
                new Claim(BlissAuthenticationOptions.AdvertiserRegistrationPendingMarkerClaimType, "true", ClaimValueTypes.String, issuer, issuer) },
                "test", "name", "roles"))
        }};
        return controller;
    }

    // Matched placement: held proposal draft -> staff offer -> advertiser exact acceptance -> order state, on real
    // PostgreSQL. No payment, reservation or delivery; stale basis refuses both issuing and accepting.
    [CampaignAuthorityPostgresFact]
    public async Task Placement_offer_acceptance_follows_only_a_current_basis()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "c06c_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var on = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [CommercialPlacementOffer.EnabledKey] = "true" }).Build();
            var off = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
            var f = new Fixture();
            var a = f.AddCreator("Creator A"); var b = f.AddCreator("Creator B");
            var quoteA = f.Quote([f.Rate(a)], [149m]); var quoteB = f.Quote([f.Rate(b)], [149m]);
            foreach (var subject in new[] { "customer" }) // one membership per advertiser (unique index)
            {
                f.Rows.Add(new AdvertiserAccountMembership { Id = Guid.NewGuid(), Subject = subject, AdvertiserId = f.Advertiser, Status = "ACTIVE", CreatedAt = f.Now });
                f.Rows.Add(new AdvertiserRegistrationReceipt { Id = Guid.NewGuid(), RequestKey = Guid.NewGuid(), Subject = subject, AdvertiserId = f.Advertiser,
                    RequestSha256 = Hash, PrivacyNoticeVersion = AdvertiserRegistrationController.PrivacyNoticeVersion,
                    TermsVersion = AdvertiserRegistrationController.TermsVersion, ProcessingConsent = true, TermsAccepted = true, CreatedAt = f.Now });
            }
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(f.Rows);
                await db.SaveChangesAsync();
            }
            async Task<JsonElement> Draft(Guid match, Guid quote, string scope)
            {
                await using var db = new BlissDbContext(options);
                return Body(await Staff(new StaffCommercialProposalController(db, Auth)).Prepare(new(match, quote, f.Workspace,
                    "SPONSORED_PARTNERSHIP", scope, Hash, true), default));
            }
            async Task<(Guid Id, string Sha)> DraftRef(Guid match, Guid quote, string scope = "One mid-roll placement in Manila")
            {
                var id = (await Draft(match, quote, scope)).GetProperty("proposalId").GetGuid();
                await using var db = new BlissDbContext(options);
                var row = await db.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x => x.Id == id);
                return (id, ControlledAiService.Hash(row.Detail!));
            }
            async Task<IActionResult> Issue((Guid Id, string Sha) draft, Microsoft.Extensions.Configuration.IConfiguration config, bool reviewed = true)
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffCommercialPlacementOfferController(db, CustomerAuth, config)).Issue(new(draft.Id, draft.Sha, reviewed), default);
            }
            async Task<IActionResult> Mine(string subject = "customer")
            {
                await using var db = new BlissDbContext(options);
                return await Customer(new AdvertiserPlacementOffersController(db, CustomerAuth, on), subject).Mine(default);
            }
            async Task<IActionResult> Accept(Guid offer, string sha, string subject = "customer", bool exact = true)
            {
                await using var db = new BlissDbContext(options);
                return await Customer(new AdvertiserPlacementOffersController(db, CustomerAuth, on), subject).Accept(new(offer, sha, exact), default);
            }
            int Status(IActionResult r) => Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode ?? 200;

            var draftA = await DraftRef(a.Match, quoteA.Quote);
            Assert.Equal(403, Status(await Issue(draftA, off)));
            Assert.Equal(400, Status(await Issue(draftA, on, reviewed: false)));
            Assert.Equal(409, Status(await Issue(draftA with { Sha = new string('b', 64) }, on)));
            var issued = Body(await Issue(draftA, on));
            Assert.Equal("OFFERED", issued.GetProperty("state").GetString());
            Assert.Equal("NOT_RESERVED", issued.GetProperty("inventory").GetString());
            Assert.True(Body(await Issue(draftA, on)).GetProperty("replay").GetBoolean());
            var offerId = issued.GetProperty("offerId").GetGuid(); var offerSha = issued.GetProperty("offerSha256").GetString()!;

            var mine = Body(await Mine());
            var item = Assert.Single(mine.GetProperty("items").EnumerateArray());
            Assert.Equal("OFFERED", item.GetProperty("state").GetString());
            Assert.Equal(149m, item.GetProperty("terms").GetProperty("fixedAdvertisingFee").GetDecimal());
            Assert.DoesNotContain("Creator A", item.GetRawText(), StringComparison.Ordinal);
            Assert.Equal(offerSha, item.GetProperty("offerSha256").GetString());

            // The issuing operator cannot accept; inexact terms are refused; the customer's exact acceptance is the order.
            Assert.Equal(403, Status(await Accept(offerId, offerSha, subject: "staff")));
            Assert.Equal(400, Status(await Accept(offerId, offerSha, exact: false)));
            Assert.Equal(409, Status(await Accept(offerId, new string('c', 64))));
            // A competing offer for the same slot (different proposal scope) issued before acceptance.
            var rival = Body(await Issue(await DraftRef(a.Match, quoteA.Quote, "One mid-roll placement in Manila, alternate brief"), on));
            var accepted = Body(await Accept(offerId, offerSha));
            Assert.Equal("ACCEPTED_HELD", accepted.GetProperty("state").GetString());
            Assert.True(accepted.GetProperty("holdExpiresAtUtc").GetDateTime() > DateTime.UtcNow.AddHours(71));
            Assert.False(accepted.GetProperty("inventoryReserved").GetBoolean());
            Assert.False(accepted.GetProperty("paymentCollected").GetBoolean());
            Assert.True(Body(await Accept(offerId, offerSha)).GetProperty("replay").GetBoolean());
            // The held slot is unavailable to the rival offer; the slot's IsAvailable flag itself is untouched.
            Assert.Equal(409, Status(await Accept(rival.GetProperty("offerId").GetGuid(), rival.GetProperty("offerSha256").GetString()!)));
            var heldStates = Body(await Mine()).GetProperty("items").EnumerateArray()
                .ToDictionary(x => x.GetProperty("offerId").GetGuid(), x => x.GetProperty("state").GetString());
            Assert.Equal("ACCEPTED_HELD", heldStates[offerId]);
            Assert.Equal("NO_LONGER_AVAILABLE", heldStates[rival.GetProperty("offerId").GetGuid()]);
            await using (var db = new BlissDbContext(options))
                Assert.True((await db.AdInventorySlots.AsNoTracking().SingleAsync(x => x.Id == a.Slot)).IsAvailable);

            // Expiry: the accepted order becomes explicitly unreserved and the rival offer is available again.
            await using (var db = new BlissDbContext(options))
            {
                var row = await db.WeddingPlannerAuditEvents.SingleAsync(x => x.Action == CommercialPlacementOffer.HoldAction);
                // One instant: the canonical ledger (Task 6) requires the exact 72 h duration.
                var heldAt = DateTime.UtcNow.AddHours(-80);
                var expired = CommercialPlacementOffer.ParseHold(row)! with { HeldAtUtc = heldAt, ExpiresAtUtc = heldAt + CommercialPlacementOffer.HoldDuration };
                row.Detail = CommercialPlacementOffer.HoldDetail(expired); row.OccurredAt = heldAt; await db.SaveChangesAsync();
            }
            heldStates = Body(await Mine()).GetProperty("items").EnumerateArray()
                .ToDictionary(x => x.GetProperty("offerId").GetGuid(), x => x.GetProperty("state").GetString());
            Assert.Equal("ACCEPTED_UNRESERVED", heldStates[offerId]);
            Assert.Equal("OFFERED", heldStates[rival.GetProperty("offerId").GetGuid()]);

            // Concurrent re-hold of the same accepted offer: exactly one generation-1 hold is written.
            async Task<IActionResult> Rehold()
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffCommercialPlacementOfferController(db, CustomerAuth, on)).Hold(new(offerId), default);
            }
            var reholds = await Task.WhenAll(Rehold(), Rehold(), Rehold());
            Assert.Contains(reholds, r => Status(r) == 200);
            Assert.All(reholds, r => Assert.Contains(Status(r), new[] { 200, 409, 503 }));
            await using (var db = new BlissDbContext(options))
            {
                var holds = await db.WeddingPlannerAuditEvents.AsNoTracking().Where(x => x.Action == CommercialPlacementOffer.HoldAction).ToListAsync();
                Assert.Equal(2, holds.Count);
                Assert.Equal(new[] { 0, 1 }, holds.Select(h => CommercialPlacementOffer.ParseHold(h)!.Generation).OrderBy(g => g));
                Assert.All(holds, h => Assert.Equal(offerId, CommercialPlacementOffer.ParseHold(h)!.OfferId));
            }
            Assert.True(Body(await Rehold()).GetProperty("replay").GetBoolean());
            Assert.Equal("ACCEPTED_HELD", Body(await Mine()).GetProperty("items").EnumerateArray()
                .Single(x => x.GetProperty("offerId").GetGuid() == offerId).GetProperty("state").GetString());
            // Task 6: explicit release binds the exact hold the operator saw (generation, hold id, reason).
            Guid slotA;
            await using (var db = new BlissDbContext(options))
                slotA = CommercialPlacementOffer.ParseHold(await db.WeddingPlannerAuditEvents.AsNoTracking().FirstAsync(x => x.Action == CommercialPlacementOffer.HoldAction))!.SlotId;
            async Task<IActionResult> Release(int generation, Guid holdId, string reason, Guid? offer = null)
            {
                await using var db = new BlissDbContext(options);
                return await Staff(new StaffCommercialPlacementOfferController(db, CustomerAuth, on))
                    .Release(new(offer ?? offerId, generation, holdId, reason, true), default);
            }
            Assert.Equal(409, Status(await Release(0, CommercialPlacementOffer.HoldId(slotA, 0), "ADVERTISER_WITHDREW")));    // expired generation, not active
            Assert.Equal(409, Status(await Release(1, CommercialPlacementOffer.HoldId(slotA, 0), "ADVERTISER_WITHDREW")));    // hold id of another generation
            Assert.Equal(409, Status(await Release(1, CommercialPlacementOffer.HoldId(slotA, 1), "ADVERTISER_WITHDREW", rival.GetProperty("offerId").GetGuid()))); // another offer
            Assert.Equal(400, Status(await Release(1, CommercialPlacementOffer.HoldId(slotA, 1), "BECAUSE")));
            var released = Body(await Release(1, CommercialPlacementOffer.HoldId(slotA, 1), "ADVERTISER_WITHDREW"));
            Assert.Equal((1, false, false), (released.GetProperty("generation").GetInt32(), released.GetProperty("replay").GetBoolean(), released.GetProperty("inventoryMutated").GetBoolean()));
            Assert.True(Body(await Release(1, CommercialPlacementOffer.HoldId(slotA, 1), "ADVERTISER_WITHDREW")).GetProperty("replay").GetBoolean());
            Assert.Equal(409, Status(await Release(1, CommercialPlacementOffer.HoldId(slotA, 1), "OPERATOR_CORRECTION")));   // same hold, different reason
            Assert.Equal("ACCEPTED_UNRESERVED", Body(await Mine()).GetProperty("items").EnumerateArray()
                .Single(x => x.GetProperty("offerId").GetGuid() == offerId).GetProperty("state").GetString());
            // Re-hold (generation 2); a request naming generation 1 replays that release and never touches generation 2.
            Assert.Equal(200, Status(await Rehold()));
            Assert.True(Body(await Release(1, CommercialPlacementOffer.HoldId(slotA, 1), "ADVERTISER_WITHDREW")).GetProperty("replay").GetBoolean());
            Assert.Equal("ACCEPTED_HELD", Body(await Mine()).GetProperty("items").EnumerateArray()
                .Single(x => x.GetProperty("offerId").GetGuid() == offerId).GetProperty("state").GetString());
            await using (var db = new BlissDbContext(options))
            {
                Assert.Equal(1, await db.WeddingPlannerAuditEvents.CountAsync(x => x.Action == InventoryHoldLedger.ReleaseAction));
                Assert.True((await db.AdInventorySlots.AsNoTracking().SingleAsync(x => x.Id == slotA)).IsAvailable);
            }

            // An offer that is not accepted cannot be held.
            Assert.Equal(409, Status(await Staff(new StaffCommercialPlacementOfferController(new BlissDbContext(options), CustomerAuth, on))
                .Hold(new(rival.GetProperty("offerId").GetGuid()), default)));

            // A basis that goes stale after the offer: no acceptance, and the offer reads as no longer available.
            var draftB = await DraftRef(b.Match, quoteB.Quote);
            var offerB = Body(await Issue(draftB, on));
            await using (var db = new BlissDbContext(options))
            {
                var slot = await db.AdInventorySlots.SingleAsync(x => x.Id == b.Slot);
                slot.IsAvailable = false; await db.SaveChangesAsync();
            }
            Assert.Equal(409, Status(await Accept(offerB.GetProperty("offerId").GetGuid(), offerB.GetProperty("offerSha256").GetString()!)));
            var states = Body(await Mine()).GetProperty("items").EnumerateArray()
                .ToDictionary(x => x.GetProperty("offerId").GetGuid(), x => x.GetProperty("state").GetString());
            Assert.Equal("NO_LONGER_AVAILABLE", states[offerB.GetProperty("offerId").GetGuid()]);
            Assert.Equal("ACCEPTED_HELD", states[offerId]);
            // Re-issuing on a stale basis is refused even though the offer record exists (basis is checked first).
            Assert.Equal(409, Status(await Issue(draftB, on)));

            await using (var verify = new BlissDbContext(options))
            {
                var acceptance = await verify.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x => x.Action == CommercialPlacementOffer.AcceptAction);
                Assert.Equal(("customer", "ADVERTISER", offerSha), (acceptance.ActorLabel, acceptance.ActorType, acceptance.Detail));
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }

    // AGM-015 T04 on real PostgreSQL with the persisted offer chain (proposal draft -> staff offer -> the advertiser's exact
    // acceptance through the real endpoint -> 72 h hold): only that exact accepted offer's match may plan the held slot;
    // the same advertiser with another match, or another advertiser, may not; and an offer on a booked slot cannot be accepted.
    [CampaignAuthorityPostgresFact]
    public async Task A_held_slot_is_plannable_only_by_the_exact_accepted_offer_and_a_booked_slot_cannot_be_accepted()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "t04_offer_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [CommercialPlacementOffer.EnabledKey] = "true" }).Build();
            var f = new Fixture();
            var a = f.AddCreator("Creator A"); var b = f.AddCreator("Creator B");
            var quoteA = f.Quote([f.Rate(a)], [149m]); var quoteB = f.Quote([f.Rate(b)], [149m]);
            var campaign = Guid.NewGuid();
            f.Rows.Add(new Campaign { Id = campaign, AdvertiserOpportunityId = f.Opportunity, Name = "T04 campaign", Status = "DRAFT", AuthorityStatus = "VERIFIED", CreatedAt = f.Now });
            f.Rows.Add(new AdvertiserAccountMembership { Id = Guid.NewGuid(), Subject = "customer", AdvertiserId = f.Advertiser, Status = "ACTIVE", CreatedAt = f.Now });
            f.Rows.Add(new AdvertiserRegistrationReceipt { Id = Guid.NewGuid(), RequestKey = Guid.NewGuid(), Subject = "customer", AdvertiserId = f.Advertiser,
                RequestSha256 = Hash, PrivacyNoticeVersion = AdvertiserRegistrationController.PrivacyNoticeVersion,
                TermsVersion = AdvertiserRegistrationController.TermsVersion, ProcessingConsent = true, TermsAccepted = true, CreatedAt = f.Now });
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(f.Rows);
                await db.SaveChangesAsync();
            }
            async Task<(Guid Id, string Sha)> DraftRef(Guid match, Guid quote)
            {
                Guid id;
                await using (var db = new BlissDbContext(options))
                    id = Body(await Staff(new StaffCommercialProposalController(db, Auth)).Prepare(new(match, quote, f.Workspace,
                        "SPONSORED_PARTNERSHIP", "One mid-roll placement in Manila", Hash, true), default)).GetProperty("proposalId").GetGuid();
                await using var read = new BlissDbContext(options);
                return (id, ControlledAiService.Hash((await read.WeddingPlannerAuditEvents.AsNoTracking().SingleAsync(x => x.Id == id)).Detail!));
            }
            async Task<JsonElement> Issue((Guid Id, string Sha) draft)
            {
                await using var db = new BlissDbContext(options);
                return Body(await Staff(new StaffCommercialPlacementOfferController(db, CustomerAuth, on)).Issue(new(draft.Id, draft.Sha, true), default));
            }
            async Task<IActionResult> Accept(JsonElement offer)
            {
                await using var db = new BlissDbContext(options);
                return await Customer(new AdvertiserPlacementOffersController(db, CustomerAuth, on), "customer")
                    .Accept(new(offer.GetProperty("offerId").GetGuid(), offer.GetProperty("offerSha256").GetString()!, true), default);
            }
            int Status(IActionResult r) => Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode ?? 200;
            async Task<CampaignPlacementResult> Plan(FixtureMember c, string key)
            {
                await using var db = new BlissDbContext(options);
                return await new CampaignPlacementService(db, new PlacementInventoryGuard(db)).BindAsync(
                    new CampaignPlacementCommand("T04_TEST", key, "staff", c.Match, campaign, c.Content, c.Slot), default);
            }

            // The advertiser's exact acceptance through the real endpoint places the 72 h hold on A's slot.
            var offerA = await Issue(await DraftRef(a.Match, quoteA.Quote));
            Assert.Equal("ACCEPTED_HELD", Body(await Accept(offerA)).GetProperty("state").GetString());
            await using (var db = new BlissDbContext(options))
            {
                var guard = new PlacementInventoryGuard(db);
                Assert.Null(await guard.RefusalAsync(a.Slot, f.Advertiser, a.Match, DateTime.UtcNow, default));                       // exact basis
                Assert.Equal(PlacementInventoryGuard.HeldForAnother, await guard.RefusalAsync(a.Slot, f.Advertiser, b.Match, DateTime.UtcNow, default)); // same advertiser, unrelated match
                Assert.Equal(PlacementInventoryGuard.HeldForAnother, await guard.RefusalAsync(a.Slot, Guid.NewGuid(), a.Match, DateTime.UtcNow, default)); // another advertiser
            }
            // End to end: the exact accepted offer's match plans the held slot; nothing else changes the slot.
            var planned = await Plan(new(a.Match, a.Content, a.Slot), "t04-exact");
            Assert.Equal("PLANNED", planned.Outcome);
            await using (var db = new BlissDbContext(options))
            {
                Assert.True((await db.AdInventorySlots.AsNoTracking().SingleAsync(x => x.Id == a.Slot)).IsAvailable);
                Assert.Equal(1, await db.WeddingPlannerAuditEvents.CountAsync(x => x.Action == CommercialPlacementOffer.HoldAction));
            }

            // A slot booked by a placement can no longer be accepted through the real endpoint, and reads as unavailable.
            var offerB = await Issue(await DraftRef(b.Match, quoteB.Quote));
            Assert.Equal("PLANNED", (await Plan(new(b.Match, b.Content, b.Slot), "t04-book-b")).Outcome);
            Assert.Equal(409, Status(await Accept(offerB)));
            await using (var db = new BlissDbContext(options))
            {
                Assert.Equal(0, await db.WeddingPlannerAuditEvents.CountAsync(x => x.Action == CommercialPlacementOffer.HoldAction && x.RequestId == b.Slot.ToString("N")));
                Assert.Equal(0, await db.WeddingPlannerAuditEvents.CountAsync(x => x.Action == CommercialPlacementOffer.AcceptAction
                    && x.Id == CommercialPlacementOffer.AcceptanceId(offerB.GetProperty("offerId").GetGuid())));
            }
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed record FixtureMember(Guid Match, Guid Content, Guid Slot);

    private static T As<T>(T controller, string subject, string role) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", subject),
                new Claim("roles", role, ClaimValueTypes.String, Auth.Authority, Auth.Authority) }, "test", "name", "roles"))
        }};
        return controller;
    }

    // Single-placement Economics desk on real PostgreSQL: evidence-backed rate -> one-line DRAFT quote at the
    // recommended target -> a different reviewer approves -> the quote is exactly what Commercial Opportunities
    // offers for the proposal draft (the #795 offer precondition). No hand-typed price, reservation or payment.
    [CampaignAuthorityPostgresFact]
    public async Task Placement_quote_desk_prices_from_evidence_and_requires_a_second_reviewer()
    {
        var connection = Environment.GetEnvironmentVariable("BLISS_TEST_POSTGRES_CONNECTION")!;
        var schema = "c06d_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection);
        await admin.OpenAsync();
        await using (var command = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", admin)) await command.ExecuteNonQueryAsync();
        try
        {
            var options = new DbContextOptionsBuilder<BlissDbContext>()
                .UseNpgsql(new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString).Options;
            var auth = new BlissAuthenticationOptions
            {
                Enabled = true, SupabaseEnabled = true, Authority = Auth.Authority,
                StaffCreativeReadinessRequested = true, StaffCreativePreparationRequested = true,
                ApprovedTestSubjects = ["staff", "lead"], ApprovedRegistrationOperatorSubjects = ["staff", "lead"]
            };
            var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [StaffPlacementQuoteController.EnabledKey] = "true" }).Build();
            var off = new ConfigurationBuilder().Build();
            var f = new Fixture();
            var a = f.AddCreator("Creator A");
            var otherMarket = Guid.NewGuid();
            f.Rows.Add(new GeographicMarket { Id = otherMarket, CountryCode = "CO", CityName = "Medellin", MarketCode = "C06D-" + otherMarket.ToString("N"),
                CurrencyCode = "USD", IsActive = true, CreatedAt = f.Now });
            f.Rows.Add(new InventoryRateBenchmark { Id = Guid.NewGuid(), GeographicMarketId = f.Market, PricingModelId = f.PricingModel,
                InventorySlotType = "MID_ROLL", RangeLow = 100m, RangeHigh = 200m, CurrencyCode = "USD", EffectiveAt = f.Now.AddDays(-1), CreatedAt = f.Now });
            await using (var db = new BlissDbContext(options))
            {
                await db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>().CreateTablesAsync();
                db.AddRange(f.Rows);
                await db.SaveChangesAsync();
            }
            string model;
            await using (var db = new BlissDbContext(options)) model = (await db.PricingModels.SingleAsync()).Code;
            StaffPlacementQuoteController Desk(BlissDbContext db, IConfiguration config) =>
                new(db, auth, config, new RateRecommendationService(db), new QuoteService(db));
            int Status(IActionResult r) => Assert.IsAssignableFrom<IStatusCodeActionResult>(r).StatusCode ?? 200;

            await using (var db = new BlissDbContext(options))
                Assert.Equal(403, Status(await As(Desk(db, off), "staff", "bliss.operator").Rate(new(a.Match, a.Slot, f.Market, model), default)));
            await using (var db = new BlissDbContext(options))
                Assert.Equal(409, Status(await As(Desk(db, on), "staff", "bliss.operator").Rate(new(a.Match, a.Slot, otherMarket, model), default)));
            JsonElement rate;
            await using (var db = new BlissDbContext(options))
                rate = Body(await As(Desk(db, on), "staff", "bliss.operator").Rate(new(a.Match, a.Slot, f.Market, model), default));
            Assert.Equal(150m, rate.GetProperty("target").GetDecimal());
            Assert.Equal("USD", rate.GetProperty("currency").GetString());
            var recommendation = rate.GetProperty("recommendationId").GetGuid();
            await using (var db = new BlissDbContext(options))
                Assert.True(Body(await As(Desk(db, on), "staff", "bliss.operator").Rate(new(a.Match, a.Slot, f.Market, model), default)).GetProperty("replay").GetBoolean());

            var planSha = rate.GetProperty("planSha256").GetString()!;
            Assert.Matches("^[0-9a-f]{64}$", planSha);
            Assert.True(rate.GetProperty("freshlyPriced").GetBoolean());
            async Task<IActionResult> Create(string subject, string plan, bool reviewed = true)
            {
                await using var db = new BlissDbContext(options);
                return await As(Desk(db, on), subject, "bliss.operator").Create(new(a.Match, recommendation, f.Workspace, plan, reviewed), default);
            }
            async Task<IActionResult> Decide(string subject, string role, Guid q, Guid v, string why)
            {
                await using var db = new BlissDbContext(options);
                return await As(Desk(db, on), subject, role).Review(new(q, v, f.Workspace, "APPROVED", why, true), default);
            }
            // Canonical ledger rows (Task 6 shape: exact 72 h, OccurredAt = HeldAtUtc), so "held" really reads HELD, not INVALID.
            async Task Hold(int generation, Guid offer, DateTime heldAt)
            {
                await using var db = new BlissDbContext(options);
                heldAt = DateTime.SpecifyKind(new DateTime(heldAt.Ticks - heldAt.Ticks % 10), DateTimeKind.Utc);
                var h = new CommercialPlacementOffer.Hold(CommercialPlacementOffer.HoldSchema, offer, a.Slot, generation, heldAt, heldAt + CommercialPlacementOffer.HoldDuration);
                db.WeddingPlannerAuditEvents.Add(new WeddingPlannerAuditEvent { Id = CommercialPlacementOffer.HoldId(a.Slot, generation), AdvertiserId = f.Advertiser,
                    WorkspaceId = f.Workspace, Action = CommercialPlacementOffer.HoldAction, ActorType = "SYSTEM", ActorLabel = "fixture", Outcome = "HELD",
                    RequestId = a.Slot.ToString("N"), Detail = CommercialPlacementOffer.HoldDetail(h), OccurredAt = heldAt });
                await db.SaveChangesAsync();
            }
            async Task<InventoryHoldLedger.State> LedgerState()
            {
                await using var db = new BlissDbContext(options);
                return (await CommercialPlacementOffer.Ledger(db, a.Slot, DateTime.UtcNow, default)).State;
            }
            async Task ClearHolds()
            {
                await using var db = new BlissDbContext(options);
                db.WeddingPlannerAuditEvents.RemoveRange(db.WeddingPlannerAuditEvents.Where(x => x.Action == CommercialPlacementOffer.HoldAction));
                await db.SaveChangesAsync();
            }

            // Plan evidence is the canonical recommendation hash, not any syntactically valid hash.
            Assert.Equal(409, Status(await Create("staff", Hash)));
            Assert.Equal(400, Status(await Create("staff", planSha, reviewed: false)));
            // A slot held for another offer is not effectively available for pricing or quoting.
            await Hold(0, Guid.NewGuid(), DateTime.UtcNow.AddHours(-1));
            Assert.Equal(InventoryHoldLedger.State.Held, await LedgerState());
            await using (var db = new BlissDbContext(options))
                Assert.Equal(409, Status(await As(Desk(db, on), "staff", "bliss.operator").Rate(new(a.Match, a.Slot, f.Market, model), default)));
            Assert.Equal(409, Status(await Create("staff", planSha)));
            await ClearHolds();
            // A malformed ledger (generation gap) fails closed.
            await Hold(1, Guid.NewGuid(), DateTime.UtcNow.AddHours(-1));
            Assert.Equal(InventoryHoldLedger.State.Invalid, await LedgerState());
            Assert.Equal(409, Status(await Create("staff", planSha)));
            await ClearHolds();
            // An expired hold (past 72 h) no longer blocks: the same predicate the ledger, offers and reconsideration use.
            await Hold(0, Guid.NewGuid(), DateTime.UtcNow.AddHours(-80));
            Assert.Equal(InventoryHoldLedger.State.Free, await LedgerState());
            await using (var db = new BlissDbContext(options))
                Assert.True(await CommercialPlacementOffer.SlotEffectivelyAvailable(db, a.Slot, (await db.AdInventorySlots.Where(x => x.Id == a.Slot)
                    .Select(x => x.ContentItem.CreatorId).SingleAsync()), null, DateTime.UtcNow, default));
            await ClearHolds();

            var quote = Body(await Create("staff", planSha));
            Assert.Equal("DRAFT", quote.GetProperty("status").GetString());
            Assert.Equal(150m, quote.GetProperty("amount").GetDecimal());
            var quoteId = quote.GetProperty("quoteId").GetGuid(); var versionId = quote.GetProperty("quoteVersionId").GetGuid();
            Assert.True(Body(await Create("staff", planSha)).GetProperty("replay").GetBoolean());
            // Replay never substitutes the author.
            Assert.Equal(409, Status(await Create("lead", planSha)));

            const string why = "Reviewed rate evidence and slot.";
            // The author cannot approve; an operator without review authority cannot either.
            Assert.Equal(403, Status(await Decide("staff", "bliss.admin", quoteId, versionId, why)));
            Assert.Equal(403, Status(await Decide("lead", "bliss.operator", quoteId, versionId, why)));
            // Stale recommendation and held slot block approval.
            DateTime pricedAt, benchmarkAsOf;
            await using (var db = new BlissDbContext(options))
            {
                var r = await db.RateRecommendations.SingleAsync(x => x.Id == recommendation);
                (pricedAt, benchmarkAsOf) = (r.CreatedAt, r.BenchmarkAsOf!.Value);
                r.CreatedAt = DateTime.UtcNow.AddDays(-8); await db.SaveChangesAsync();
            }
            Assert.Equal(409, Status(await Decide("lead", "bliss.admin", quoteId, versionId, why)));
            // Changed recommendation evidence (benchmark date, still fresh, same amount) no longer matches the reviewed plan digest.
            await using (var db = new BlissDbContext(options))
            {
                var r = await db.RateRecommendations.SingleAsync(x => x.Id == recommendation);
                r.CreatedAt = pricedAt; r.BenchmarkAsOf = benchmarkAsOf.AddDays(-1); await db.SaveChangesAsync();
            }
            Assert.Equal(409, Status(await Decide("lead", "bliss.admin", quoteId, versionId, why)));
            await using (var db = new BlissDbContext(options))
            {
                var r = await db.RateRecommendations.SingleAsync(x => x.Id == recommendation);
                r.BenchmarkAsOf = benchmarkAsOf; await db.SaveChangesAsync();
            }
            await Hold(0, Guid.NewGuid(), DateTime.UtcNow.AddHours(-1));
            Assert.Equal(InventoryHoldLedger.State.Held, await LedgerState());
            Assert.Equal(409, Status(await Decide("lead", "bliss.admin", quoteId, versionId, why)));
            await ClearHolds();

            var approved = Body(await Decide("lead", "bliss.admin", quoteId, versionId, why));
            Assert.Equal("APPROVED", approved.GetProperty("status").GetString());
            Assert.False(approved.GetProperty("paymentAuthorized").GetBoolean());
            Assert.True(Body(await Decide("lead", "bliss.admin", quoteId, versionId, why)).GetProperty("replay").GetBoolean());
            // Replay is exact: a different rationale is not a replay.
            Assert.Equal(409, Status(await Decide("lead", "bliss.admin", quoteId, versionId, why + " Edited.")));

            // Integration: Commercial Opportunities now offers exactly this quote for the sponsored proposal draft.
            await using (var db = new BlissDbContext(options))
            {
                var read = Body(await Staff(new StaffCommercialOpportunityController(db, Auth)).Read(null, a.Match, 1, default));
                Assert.True(Ids(read, "quoteOptions").SetEquals(new[] { quoteId }));
            }
            await using (var db = new BlissDbContext(options))
                Assert.Equal("DRAFT_HELD", Body(await Staff(new StaffCommercialProposalController(db, Auth)).Prepare(new(a.Match, quoteId, f.Workspace,
                    "SPONSORED_PARTNERSHIP", "One mid-roll placement in Manila", Hash, true), default)).GetProperty("status").GetString());
        }
        finally
        {
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE", admin);
            await command.ExecuteNonQueryAsync();
        }
    }
}
