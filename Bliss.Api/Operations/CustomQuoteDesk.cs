using System.Data;
using System.Globalization;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bliss.Api.Operations;

// Issue #891 stage 3: the staff Commercial Desk composer. It turns ONE approved single-placement quote (the existing
// placement desk: evidence-backed rate, author, different reviewer) into an individualized country-native offer.
// Every amount, the currency, the market, the advertiser and the approval come from server records; staff choose
// only the margin (basis points), the tax basis they verified, and the validity period. Default-off; issuance is a
// second, separate default-off switch. Nothing is shown to the customer, offered, charged or paid here.
public static class CustomQuoteDesk
{
    public const string EnabledKey = "Runtime:CustomQuoteDesk:Enabled";
    public const string IssuanceEnabledKey = "Runtime:CustomQuoteDesk:IssuanceEnabled";
    // Server-held HMAC key for QuoteBinding (base64, at least 32 bytes). Never in code, the database or a response.
    public const string BindingKeySetting = "CustomQuotes:BindingKey";
    public const int MaximumValidDays = 30;

    // Commission policy bounds (basis points) come from private configuration, never from code or a request. Without a
    // valid policy the desk previews for information only and refuses issuance (fail-closed).
    public const string CommissionMinimumKey = "Runtime:CustomQuoteDesk:CommissionPolicy:MinimumBasisPoints";
    public const string CommissionMaximumKey = "Runtime:CustomQuoteDesk:CommissionPolicy:MaximumBasisPoints";

    public static CommissionPolicy? Commission(IConfiguration config)
    {
        var policy = new CommissionPolicy(config.GetValue<int?>(CommissionMinimumKey) ?? 0, config.GetValue<int?>(CommissionMaximumKey) ?? 0);
        return policy.Valid ? policy : null;
    }

    public static bool DeskEnabled(IConfiguration config) => config.GetValue<bool>(EnabledKey);
    public static bool IssuanceEnabled(IConfiguration config) => DeskEnabled(config) && config.GetValue<bool>(IssuanceEnabledKey);

    public static byte[]? BindingKey(IConfiguration config)
    {
        var value = config[BindingKeySetting];
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { var key = Convert.FromBase64String(value.Trim()); return key.Length >= 32 ? key : null; }
        catch (FormatException) { return null; }
    }

    // PlanSha256: the placement desk's canonical digest of the recommendation evidence (match, slot, market, currency,
    // target, benchmark date, pricing rule, priced-at). Bound into the preview so any change to that evidence refuses.
    public sealed record DeskLine(Guid LineItemId, Guid RateRecommendationId, string Description, decimal LineAmount,
        string CurrencyCode, bool EvidenceCurrent, string PlanSha256);

    // Everything the composer reads, loaded from server records (see LoadAsync). No field comes from the client.
    public sealed record DeskSnapshot(
        Guid QuoteId, string QuoteStatus, string QuoteSource, Guid? VersionId, string VersionCurrency, string VersionAuthor,
        Guid? ApprovalDecisionId, string? ApprovalDecision, Guid? ApprovalVersionId, string? ApprovalSource, string? ApprovalReviewer,
        string QuoteRequestedBy,
        Guid? AdvertiserId, string? OpportunityCountry,
        Guid? MarketId, string? MarketCountry, string? MarketCurrency, bool MarketActive,
        Guid? MarketProfileId, string? MarketProfileVerification, DateTime? MarketProfileEffectiveAt, int? MarketProfileVersion,
        IReadOnlyList<DeskLine> Lines, IReadOnlyList<string> EligibilityFailures,
        IReadOnlyList<BenchmarkEvidence>? Benchmarks = null, CustomerBudget? Budget = null, string? BudgetLinkState = null);

    // The customer's own stated budget, from a server record of what the customer submitted (never a staff or request
    // field). Evaluated only in the quote's own currency; it never changes the price or the customer terms.
    // MarketCountryCode: the market the customer stated it for (null for legacy callers); a different market than the
    // quote's is reported as CUSTOMER_BUDGET_MARKET_MISMATCH, never silently applied.
    public sealed record CustomerBudget(Guid RecordId, decimal Amount, string CurrencyCode, string Source, string? MarketCountryCode = null);

    // A market benchmark observation (Economics) as stored: the only evidence an extra cost line may cite.
    public sealed record BenchmarkEvidence(Guid Id, Guid? MarketId, string? CurrencyCode, decimal? Value, decimal? RangeLow, decimal? RangeHigh,
        string VerificationStatus, bool SourceApproved, DateTime RetrievedAt, string Metric, Guid? ResearchSourceId);

    // A staff-selected cost beyond the placement: production, coordination, media or third party. Staff choose the kind,
    // description, cited benchmark and quantity only; the unit amount is the benchmark's own observed value (no client
    // amount), in the quote's own currency and market.
    public sealed record ExtraCostInput(string? Kind, string? Description, Guid BenchmarkObservationId, int Quantity);

    // Staff decisions only: no amount, currency, timestamp or identity.
    // ExtraCosts are optional; absent, every digest is byte-identical to before.
    // CommissionBasisPoints: the staff-chosen commission rate, used only when a commission policy is configured (it
    // must lie within the policy, and MarginBasisPoints must then be 0).
    public sealed record DeskInput(int MarginBasisPoints, string? TaxJurisdiction, int TaxBasisPoints, string? TaxSourceReference,
        bool TaxVerified, int ValidDays, IReadOnlyList<ExtraCostInput>? ExtraCosts = null, int? CommissionBasisPoints = null)
    {
        public bool HasExtras => ExtraCosts is { Count: > 0 };
    }

    public static readonly string[] ExtraCostKinds = ["PRODUCTION", "COORDINATION", "MEDIA", "THIRD_PARTY"];
    public const int MaximumExtraCosts = 10;
    public const int MaximumExtraQuantity = 1000;
    public static readonly TimeSpan MaximumBenchmarkAge = TimeSpan.FromDays(365);
    public const string ScopeWithServices = "PLACEMENT_AND_SERVICES";

    // TermsJson: the immutable customer terms document, built only from server records (scope, line descriptions,
    // amounts, tax basis, validity). Its exact text is stored with the offer and its SHA-256 is part of the binding.
    public sealed record DeskComposition(IReadOnlyList<string> Missing, CustomQuoteRequest? Request, QuoteComputation? Computation,
        string PreviewSha256, string CostEvidenceJson, string TermsJson, string TermsSha256,
        IReadOnlyList<PlacementSplit>? CommissionSplits = null);

    // NOT_EVALUATED (no budget given), WITHIN_BUDGET or EXCEEDS_BUDGET; staff-only, never part of the customer terms.
    public static string BudgetFitCode(DeskComposition c, DeskSnapshot s) =>
        s.Budget is null || c.Computation is not { Status: QuoteComputationStatus.Ready } computation ? "NOT_EVALUATED"
        : computation.BudgetFit == BudgetFit.WithinBudget ? "WITHIN_BUDGET" : "EXCEEDS_BUDGET";

    public static string Terms(DeskSnapshot s, CustomQuoteRequest request, QuoteComputation c, DeskInput input) => JsonSerializer.Serialize(new
    {
        schema = "alpha.custom-quote-terms/v1",
        scope = request.Costs.Any(x => x.Kind != "CREATOR_PLACEMENT") ? ScopeWithServices : StaffCustomQuoteDeskController.Scope,
        orderReference = request.OrderReference, offerVersion = request.VersionNumber, currency = c.CurrencyCode,
        lines = s.Lines.Select(l => new { kind = "CREATOR_PLACEMENT", description = l.Description })
            .Concat(request.Costs.Where(x => x.Kind != "CREATOR_PLACEMENT").Select(x => new { kind = x.Kind, description = x.Description })),
        servicesMinor = c.SubtotalMinor is long sub && c.MarginMinor is long margin ? sub + margin : (long?)null,
        taxJurisdiction = request.Tax?.Jurisdiction, taxBasisPoints = request.Tax?.RateBasisPoints, taxMinor = c.TaxMinor, totalMinor = c.TotalMinor,
        validDays = input.ValidDays, agreementOnly = true, paymentInstructionsIncluded = false
    });

    // Digest of exactly what the issuer typed. Stored with the offer; a replay must present the same inputs, so an
    // old preview digest can never replay an offer for changed margin, tax or validity.
    public static string InputSha256(Guid quoteId, DeskInput input)
    {
        var v1 = ControlledAiService.Hash(JsonSerializer.Serialize(new
        {
            schema = "alpha.custom-quote-input/v1", quoteId, margin = input.MarginBasisPoints, taxJurisdiction = input.TaxJurisdiction?.Trim(),
            taxBasisPoints = input.TaxBasisPoints, taxSource = input.TaxSourceReference?.Trim(), taxVerified = input.TaxVerified,
            validDays = input.ValidDays
        }));
        var v2 = !input.HasExtras ? v1   // unchanged for every offer issued without extras
            : ControlledAiService.Hash(JsonSerializer.Serialize(new
            {
                schema = "alpha.custom-quote-input/v2", v1,
                extraCosts = (input.ExtraCosts ?? []).Select(x => new
                {
                    kind = x.Kind, description = x.Description?.Trim(), benchmark = x.BenchmarkObservationId, quantity = x.Quantity
                })
            }));
        return input.CommissionBasisPoints is not int rate ? v2
            : ControlledAiService.Hash(JsonSerializer.Serialize(new { schema = "alpha.custom-quote-input/commission-v1", v2, commissionBasisPoints = rate }));
    }

    public static string OrderReference(Guid quoteId, int offerVersion) =>
        "AQ-" + quoteId.ToString("N")[..12].ToUpperInvariant() + "-V" + offerVersion.ToString(CultureInfo.InvariantCulture);

    // Exact conversion of a stored decimal amount to ISO 4217 minor units; refuses (never rounds) a fractional result.
    public static bool TryMinorUnits(decimal amount, string? currencyCode, out long minor)
    {
        minor = 0;
        if (!Iso4217.TryExponent(currencyCode, out var exponent) || amount <= 0) return false;
        var scaled = amount;
        // Decimal scaling can overflow before the range check (for example decimal.MaxValue in a 2- or 3-decimal
        // currency); that is an unrepresentable amount, refused like any other, never thrown or rounded.
        try { for (var i = 0; i < exponent; i++) scaled *= 10m; }
        catch (OverflowException) { return false; }
        if (scaled != decimal.Truncate(scaled) || scaled > long.MaxValue) return false;
        minor = (long)scaled;
        return true;
    }

    // With a commission policy, each approved placement line's creator rate is the creator's floor F and the line is priced
    // at the smallest placement P whose exact split pays the creator at least F with ALPHA's commission at the requested
    // rate inside the policy (settled per line, so every line and therefore the whole is within the policy). Extra costs
    // pass through at their evidence-backed cost with no markup, and the cost-plus margin must be 0. Without a policy the
    // legacy composition is unchanged (digests included); the controller then refuses issuance.
    public static DeskComposition Compose(DeskSnapshot s, DeskInput input, int offerVersion, DateTimeOffset now, CommissionPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(input);
        var missing = new List<string>();
        var splits = policy is null ? null : new List<PlacementSplit>();
        if (policy is not null)
        {
            if (input.MarginBasisPoints != 0) missing.Add("MARGIN_NOT_PERMITTED_UNDER_COMMISSION_POLICY");
            if (input.CommissionBasisPoints is not int requested || !policy.Allows(requested)) missing.Add("COMMISSION_RATE_REQUIRED");
        }
        else if (input.CommissionBasisPoints is not null) missing.Add("COMMISSION_POLICY_NOT_CONFIGURED");
        if (s.QuoteSource != StaffPlacementQuoteController.Source || s.QuoteStatus != "APPROVED" || s.VersionId is null
            || s.ApprovalDecision != "APPROVED" || s.ApprovalVersionId != s.VersionId || s.ApprovalDecisionId is null)
            missing.Add("APPROVED_PLACEMENT_QUOTE_REQUIRED");
        // Provenance: only the placement desk's own review decision counts, and its reviewer must be independent of
        // both the version author and the quote requester. A generic or same-person approval never composes.
        if (s.ApprovalSource != StaffPlacementQuoteController.ReviewSource) missing.Add("PLACEMENT_APPROVAL_SOURCE_REQUIRED");
        if (string.IsNullOrWhiteSpace(s.ApprovalReviewer) || string.Equals(s.ApprovalReviewer, s.VersionAuthor, StringComparison.Ordinal)
            || string.Equals(s.ApprovalReviewer, s.QuoteRequestedBy, StringComparison.Ordinal))
            missing.Add("INDEPENDENT_REVIEWER_REQUIRED");
        if (s.AdvertiserId is null || s.AdvertiserId == Guid.Empty) missing.Add("ADVERTISER_IDENTITY_REQUIRED");
        if (s.MarketId is null || !s.MarketActive) missing.Add("ACTIVE_MARKET_REQUIRED");
        else if (!string.Equals(s.MarketCountry, s.OpportunityCountry, StringComparison.Ordinal)) missing.Add("MARKET_COUNTRY_MISMATCH");
        foreach (var failure in s.EligibilityFailures) missing.Add("CURRENT_PLACEMENT_ELIGIBILITY_REQUIRED:" + failure);
        if (!input.TaxVerified) missing.Add("TAX_BASIS_STAFF_VERIFICATION_REQUIRED");
        if (input.ValidDays is < 1 or > MaximumValidDays) missing.Add("VALIDITY_PERIOD_REQUIRED");

        var costs = new List<CostLine>();
        var evidence = new List<object>();
        for (var i = 0; i < s.Lines.Count; i++)
        {
            var line = s.Lines[i];
            if (!TryMinorUnits(line.LineAmount, line.CurrencyCode, out var minor)) { missing.Add($"COST_AMOUNT_NOT_EXACT_MINOR_UNITS:{i}"); continue; }
            if (policy is not null)
            {
                if (input.CommissionBasisPoints is not int rate || !policy.Allows(rate)) continue;   // reported above
                var split = PlacementSettlement.MinimumPlacement(minor, rate, policy);
                if (!split.Feasible) { missing.Add($"PLACEMENT_COMMISSION_INFEASIBLE:{i}:{split.Refusal}"); continue; }
                splits!.Add(split);
                costs.Add(new CostLine("CREATOR_PLACEMENT", line.Description, split.PlacementMinor, line.CurrencyCode,
                    "rate-recommendation:" + line.RateRecommendationId.ToString("D"), line.EvidenceCurrent));
                evidence.Add(new { kind = "CREATOR_PLACEMENT", lineItemId = line.LineItemId, rateRecommendationId = line.RateRecommendationId,
                    creatorFloorMinor = minor, placementMinor = split.PlacementMinor, alphaMinor = split.AlphaMinor,
                    creatorMinor = split.CreatorMinor, requestedBasisPoints = split.RequestedBasisPoints,
                    policyMinimumBasisPoints = policy.MinimumBasisPoints, policyMaximumBasisPoints = policy.MaximumBasisPoints,
                    currency = line.CurrencyCode, evidenceCurrent = line.EvidenceCurrent, planSha256 = line.PlanSha256 });
                continue;
            }
            costs.Add(new CostLine("CREATOR_PLACEMENT", line.Description, minor, line.CurrencyCode,
                "rate-recommendation:" + line.RateRecommendationId.ToString("D"), line.EvidenceCurrent));
            evidence.Add(new { kind = "CREATOR_PLACEMENT", lineItemId = line.LineItemId, rateRecommendationId = line.RateRecommendationId,
                amountMinor = minor, currency = line.CurrencyCode, evidenceCurrent = line.EvidenceCurrent, planSha256 = line.PlanSha256 });
        }

        // Extra costs: each cites one verified, fresh benchmark observation of THIS market and currency from an approved
        // research source, priced at its own observed value x quantity. Never converted, defaulted or picked from a range.
        // If any extra cost does not qualify, nothing is priced (a partial total would understate the quote).
        var extras = input.ExtraCosts ?? [];
        var extraRefused = extras.Count > MaximumExtraCosts;
        if (extraRefused) missing.Add("EXTRA_COSTS_LIMIT");
        var before = missing.Count;
        for (var i = 0; i < extras.Count && i < MaximumExtraCosts; i++)
        {
            var x = extras[i];
            var description = x.Description?.Trim();
            if (x.Kind is null || !ExtraCostKinds.Contains(x.Kind, StringComparer.Ordinal)) { missing.Add($"EXTRA_COST_KIND_REQUIRED:{i}"); continue; }
            if (description is not { Length: > 0 and <= 200 } || description.Any(char.IsControl)) { missing.Add($"EXTRA_COST_DESCRIPTION_REQUIRED:{i}"); continue; }
            if (x.Quantity is < 1 or > MaximumExtraQuantity) { missing.Add($"EXTRA_COST_QUANTITY_REQUIRED:{i}"); continue; }
            var b = s.Benchmarks?.SingleOrDefault(y => y.Id == x.BenchmarkObservationId);
            if (b is null) { missing.Add($"EXTRA_COST_EVIDENCE_REQUIRED:{i}"); continue; }
            if (b.VerificationStatus != "VERIFIED" || !b.SourceApproved || b.ResearchSourceId is null)
                { missing.Add($"EXTRA_COST_VERIFIED_EVIDENCE_REQUIRED:{i}"); continue; }
            if (s.MarketId is null || b.MarketId != s.MarketId) { missing.Add($"EXTRA_COST_MARKET_MISMATCH:{i}"); continue; }
            if (!string.Equals(b.CurrencyCode, s.VersionCurrency, StringComparison.Ordinal)) { missing.Add($"EXTRA_COST_LOCAL_CURRENCY_REQUIRED:{i}"); continue; }
            if (now.UtcDateTime - DateTime.SpecifyKind(b.RetrievedAt, DateTimeKind.Utc) > MaximumBenchmarkAge || b.RetrievedAt > now.UtcDateTime)
                { missing.Add($"EXTRA_COST_EVIDENCE_STALE:{i}"); continue; }
            if (b.Value is not decimal unit) { missing.Add($"EXTRA_COST_POINT_VALUE_REQUIRED:{i}"); continue; }
            if (!TryMinorUnits(unit, s.VersionCurrency, out var unitMinor)) { missing.Add($"COST_AMOUNT_NOT_EXACT_MINOR_UNITS:extra:{i}"); continue; }
            long minor;
            try { minor = checked(unitMinor * x.Quantity); }
            catch (OverflowException) { missing.Add($"EXTRA_COST_AMOUNT_OUT_OF_RANGE:{i}"); continue; }
            costs.Add(new CostLine(x.Kind, description, minor, s.VersionCurrency, "benchmark:" + b.Id.ToString("D"), true));
            evidence.Add(new { kind = x.Kind, description, benchmarkObservationId = b.Id, researchSourceId = b.ResearchSourceId, metric = b.Metric,
                unitAmountMinor = unitMinor, quantity = x.Quantity, amountMinor = minor, currency = s.VersionCurrency,
                retrievedAt = DateTime.SpecifyKind(b.RetrievedAt, DateTimeKind.Utc) });
        }
        extraRefused |= missing.Count > before;
        // A placement line that could not be priced exactly makes any total partial: report no amounts at all rather
        // than a total computed from the surviving lines (the request is already withheld whenever anything is missing).
        if (missing.Any(m => m.StartsWith("COST_AMOUNT_NOT_EXACT_MINOR_UNITS:", StringComparison.Ordinal))) extraRefused = true;
        if (policy is not null && missing.Any(m => m.StartsWith("PLACEMENT_COMMISSION_INFEASIBLE:", StringComparison.Ordinal)
            || m == "COMMISSION_RATE_REQUIRED")) extraRefused = true;
        long? budgetMinor = null;
        if (s.Budget is { } stated)
        {
            if (stated.MarketCountryCode is { } budgetMarket && !string.Equals(budgetMarket, s.MarketCountry, StringComparison.Ordinal))
                missing.Add("CUSTOMER_BUDGET_MARKET_MISMATCH");
            else if (!string.Equals(stated.CurrencyCode, s.VersionCurrency, StringComparison.Ordinal)) missing.Add("CUSTOMER_BUDGET_CURRENCY_MISMATCH");
            else if (!TryMinorUnits(stated.Amount, s.VersionCurrency, out var bm)) missing.Add("CUSTOMER_BUDGET_INVALID");
            else budgetMinor = bm;
        }

        var market = new MarketEvidence(s.MarketCountry ?? string.Empty, s.MarketCurrency ?? string.Empty, s.MarketProfileId,
            s.MarketProfileId is null ? EvidenceStatus.Missing
                : s.MarketProfileVerification == "VERIFIED" ? EvidenceStatus.Verified : EvidenceStatus.Unverified,
            s.MarketProfileEffectiveAt is DateTime e ? (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(e, DateTimeKind.Utc)) : null);
        var tax = new TaxBasis(input.TaxJurisdiction?.Trim() ?? string.Empty, input.TaxBasisPoints, input.TaxSourceReference?.Trim() ?? string.Empty,
            input.TaxVerified);
        var request = new CustomQuoteRequest(s.QuoteId, offerVersion, s.AdvertiserId ?? Guid.Empty, OrderReference(s.QuoteId, offerVersion),
            market, s.VersionCurrency, costs, input.MarginBasisPoints, tax, budgetMinor, QuoteBinding.WholeSeconds(now),
            TimeSpan.FromDays(Math.Clamp(input.ValidDays, 0, MaximumValidDays + 1)));
        var computation = CustomQuoteCalculator.Compute(request);
        foreach (var code in computation.Missing) if (!missing.Contains(code, StringComparer.Ordinal)) missing.Add(code);
        if (extraRefused)
            computation = computation with
            {
                Status = QuoteComputationStatus.InformationRequired, Missing = missing.ToList(), SubtotalMinor = null, MarginMinor = null,
                TaxMinor = null, TotalMinor = null, BudgetFit = BudgetFit.NotProvided, ExpiresAt = null
            };

        var terms = Terms(s, request, computation, input);
        var termsSha = ControlledAiService.Hash(terms);
        // What the issuing staff member confirms. Recomputed from current records at issuance; timestamps excluded.
        var preview = ControlledAiService.Hash(JsonSerializer.Serialize(new
        {
            schema = "alpha.custom-quote-preview/v1", quoteId = s.QuoteId, offerVersion, sourceQuoteVersionId = s.VersionId,
            approvalDecisionId = s.ApprovalDecisionId, approvalSource = s.ApprovalSource, approvalReviewer = s.ApprovalReviewer,
            advertiserId = s.AdvertiserId, currency = s.VersionCurrency,
            marketId = s.MarketId, marketProfileId = s.MarketProfileId, marketProfileVersion = s.MarketProfileVersion,
            marketProfileVerification = s.MarketProfileVerification,
            marketProfileEffectiveAt = s.MarketProfileEffectiveAt?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture),
            costs = costs.Select(c => new { c.EvidenceReference, c.AmountMinor, c.Verified }),
            plans = s.Lines.Select(l => l.PlanSha256),
            margin = input.MarginBasisPoints, taxJurisdiction = tax.Jurisdiction, taxBasisPoints = tax.RateBasisPoints,
            taxSource = tax.SourceReference, taxVerified = tax.Verified, validDays = input.ValidDays,
            total = computation.TotalMinor, termsSha256 = termsSha
        }));
        // Commission mode: the policy, requested rate and every exact split are bound to the preview (v1 unchanged otherwise).
        if (policy is not null)
            preview = ControlledAiService.Hash(JsonSerializer.Serialize(new
            {
                schema = "alpha.custom-quote-preview/commission-v1", v1 = preview, policyMinimum = policy.MinimumBasisPoints,
                policyMaximum = policy.MaximumBasisPoints, requested = input.CommissionBasisPoints,
                splits = (splits ?? []).Select(x => new { x.PlacementMinor, x.AlphaMinor, x.CreatorMinor })
            }));
        // The customer's stated budget changes no amount; bound to the preview only when given (v1 unchanged otherwise).
        if (s.Budget is { } budgetRecord)
            preview = ControlledAiService.Hash(JsonSerializer.Serialize(new
            {
                schema = "alpha.custom-quote-preview/v2", v1 = preview, budgetRecordId = budgetRecord.RecordId, budgetMinor,
                budgetCurrency = budgetRecord.CurrencyCode, budgetFit = computation.BudgetFit.ToString()
            }));
        var costEvidence = JsonSerializer.Serialize(evidence.Select(x => (object)x).Append(new
        {
            // Stored as a JSON string so its exact bytes (and so its SHA-256) survive jsonb normalization.
            kind = "CUSTOMER_TERMS", termsSha256 = termsSha, document = terms
        }).Append(new
        {
            kind = "PROVENANCE", sourceQuoteVersionId = s.VersionId, approvalDecisionId = s.ApprovalDecisionId, marketId = s.MarketId,
            marketProfileId = s.MarketProfileId, marketProfileVersion = s.MarketProfileVersion, previewSha256 = preview,
            inputSha256 = InputSha256(s.QuoteId, input)
        }).Concat(BudgetEvidence(budgetMinor, s, computation)));
        return new DeskComposition(missing, missing.Count == 0 ? request : null, computation, preview, costEvidence, terms, termsSha, splits);
    }

    private static IEnumerable<object> BudgetEvidence(long? budgetMinor, DeskSnapshot s, QuoteComputation computation)
    {
        if (budgetMinor is null || s.Budget is null) yield break;
        yield return new
        {
            kind = "CUSTOMER_BUDGET", recordId = s.Budget.RecordId, amountMinor = budgetMinor, currency = s.Budget.CurrencyCode,
            source = s.Budget.Source, fit = computation.BudgetFit.ToString()
        };
    }

    public static async Task<DeskSnapshot?> LoadAsync(BlissDbContext db, Guid quoteId, DateTime now, CancellationToken ct,
        IReadOnlyCollection<Guid>? benchmarkIds = null)
    {
        (CustomerBudget? Budget, string LinkState) budget;
        var q = await db.Quotes.AsNoTracking()
            .Include(x => x.AdvertiserOpportunity!).ThenInclude(o => o.AdvertiserProgram)
            .Include(x => x.Versions).ThenInclude(v => v.LineItems).ThenInclude(l => l.RateRecommendation)
            .AsSplitQuery().SingleOrDefaultAsync(x => x.Id == quoteId, ct);
        if (q is null) return null;
        var v = q.Versions.SingleOrDefault(x => x.VersionNumber == q.CurrentVersionNumber);
        var approval = await db.QuoteApprovalDecisions.AsNoTracking().Where(x => x.QuoteId == q.Id)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(ct);
        var lines = v?.LineItems.OrderBy(l => l.SortOrder).ToList() ?? [];
        var marketIds = lines.Select(l => l.RateRecommendation.GeographicMarketId).Distinct().ToArray();
        var market = marketIds.Length == 1
            ? await db.GeographicMarkets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == marketIds[0], ct) : null;
        var profile = market is null ? null : await db.MarketEconomicProfiles.AsNoTracking()
            .Where(x => x.GeographicMarketId == market.Id && x.EffectiveAt <= now && x.SupersededAt == null)
            .OrderByDescending(x => x.Version).ThenByDescending(x => x.EffectiveAt).FirstOrDefaultAsync(ct);
        // Current eligibility, re-checked exactly as the placement desk checks it at approval: one line at the
        // recommended target, a current approved match for the same creator and opportunity, the reviewed plan digest
        // still equal to the current recommendation evidence, and effectively available inventory.
        var failures = new List<string>();
        var plans = new Dictionary<Guid, string>();
        if (v is null || lines.Count != 1) failures.Add("PLACEMENT_SINGLE_LINE_REQUIRED");
        else
        {
            var line = lines[0]; var rate = line.RateRecommendation;
            var m = rate.BlissMatchId is Guid matchId ? await StaffPlacementQuoteController.CurrentApprovedMatchAsync(db, matchId, ct) : null;
            if (m is null || rate.CreatorId != m.CreatorId || rate.AdvertiserOpportunityId != q.AdvertiserOpportunityId)
                failures.Add("CURRENT_APPROVED_MATCH_REQUIRED");
            else
            {
                var plan = StaffPlacementQuoteController.PlanSha256(m.Id, rate);
                plans[line.Id] = plan;
                if (rate.SourceSystem != StaffPlacementQuoteController.Source || v.RevisionReason != StaffPlacementQuoteController.PlanNote(plan))
                    failures.Add("PLAN_EVIDENCE_CHANGED");
                if (market is null || market.CountryCode != m.AdvertiserOpportunity.MarketCountryCode) failures.Add("OPPORTUNITY_MARKET_REQUIRED");
                if (rate.AdInventorySlotId is not Guid slot
                    || !await CommercialPlacementOffer.SlotEffectivelyAvailable(db, slot, m.CreatorId, rate.ContentItemId, now, ct))
                    failures.Add("INVENTORY_UNAVAILABLE");
            }
            if (line.Quantity != 1 || line.UnitAmount != rate.RangeTarget || line.LineAmount != rate.RangeTarget
                || v.TotalAmount != rate.RangeTarget || v.CurrencyCode != rate.CurrencyCode)
                failures.Add("QUOTED_AMOUNT_NOT_RECOMMENDATION");
        }
        return new DeskSnapshot(q.Id, q.Status, q.SourceSystem, v?.Id, v?.CurrencyCode ?? string.Empty, v?.CreatedBy ?? string.Empty,
            approval?.Id, approval?.Decision, approval?.QuoteVersionId, approval?.SourceSystem, approval?.ReviewerLabel, q.RequestedBy,
            q.AdvertiserOpportunity?.AdvertiserProgram?.AdvertiserId, q.AdvertiserOpportunity?.MarketCountryCode,
            market?.Id, market?.CountryCode, market?.CurrencyCode, market?.IsActive == true,
            profile?.Id, profile?.VerificationStatus, profile?.EffectiveAt, profile?.Version,
            lines.Select(l => new DeskLine(l.Id, l.RateRecommendationId, l.Description, l.LineAmount, l.CurrencyCode,
                l.RateRecommendation.SourceSystem == StaffPlacementQuoteController.Source
                && l.RateRecommendation.ConfidenceLevel != "UNKNOWN"
                && StaffPlacementQuoteController.Fresh(l.RateRecommendation, now),
                plans.TryGetValue(l.Id, out var p) ? p : string.Empty)).ToList(),
            // AGM-015 T02: the advertiser's own latest stated budget (authenticated statement), never a staff or request field.
            failures, await BenchmarksAsync(db, benchmarkIds, ct),
            Budget: (budget = await CustomerBudgetWithLinkAsync(db, q.AdvertiserOpportunity?.AdvertiserProgram?.AdvertiserId,
                q.AdvertiserOpportunityId, ct)).Budget, BudgetLinkState: budget.LinkState);
    }

    // The budget the quote's advertiser stated for exactly the quote's opportunity, or an exact statement staff explicitly
    // linked to it (CustomerBudgetLinks; never an implicit fallback to another opportunity or an advertiser-wide row), in exact minor units of its own currency, with its stated market. Read on the context's own
    // connection and inside its current transaction when one is open (issuance), so the record bound into the preview is
    // read in the issuing snapshot. Absent (none stated, table not installed, non-PostgreSQL store): NOT_EVALUATED.
    public static async Task<CustomerBudget?> CustomerBudgetAsync(BlissDbContext db, Guid? advertiserId, Guid? opportunityId, CancellationToken ct) =>
        (await CustomerBudgetWithLinkAsync(db, advertiserId, opportunityId, ct)).Budget;

    // LinkState: the read-time state of the latest staff link for this opportunity (CustomerBudgetLinks), shown to staff.
    // A link decision newer than any direct statement that is no longer CURRENT withholds the budget (NOT_EVALUATED);
    // it never falls back to an older statement the link had superseded.
    public static async Task<(CustomerBudget? Budget, string LinkState)> CustomerBudgetWithLinkAsync(BlissDbContext db, Guid? advertiserId,
        Guid? opportunityId, CancellationToken ct)
    {
        if (advertiserId is not Guid id || id == Guid.Empty || opportunityId is not Guid opportunity || opportunity == Guid.Empty
            || db.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL") return (null, CustomerBudgetLinks.None);
        var connection = (Npgsql.NpgsqlConnection)db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            var tx = db.Database.CurrentTransaction?.GetDbTransaction() as Npgsql.NpgsqlTransaction;
            var latest = await CustomerBudgetStatements.LatestAsync(connection, tx, id, opportunity, ct);
            // A staff-reviewed link from the customer's own statement (e.g. on its draft) to this verified opportunity
            // counts too; whichever is more recent (a newer direct statement, or a newer link) is the current budget.
            var link = await CustomerBudgetLinks.EvaluateAsync(db, id, opportunity, ct);
            CustomerBudget? direct = latest is null ? null
                : new CustomerBudget(latest.Id, latest.Amount, latest.CurrencyCode, CustomerBudgetStatements.Source, latest.MarketCountryCode);
            if (link.State == CustomerBudgetLinks.None || link.DecidedAt is not DateTime decided
                || latest is not null && latest.StatedAt >= decided) return (direct, link.State);
            return link.State == CustomerBudgetLinks.Current && link.Statement is { } s
                ? (new CustomerBudget(s.Id, s.Amount, s.CurrencyCode, CustomerBudgetLinks.LinkedSource, s.MarketCountryCode), link.State)
                : (null, link.State);
        }
        finally
        {
            if (opened) await db.Database.CloseConnectionAsync();
        }
    }

    // The cited benchmark observations exactly as stored (bounded); the composer decides whether each one qualifies.
    private static async Task<IReadOnlyList<BenchmarkEvidence>> BenchmarksAsync(BlissDbContext db, IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        if (ids is not { Count: > 0 }) return [];
        var wanted = ids.Distinct().Take(MaximumExtraCosts).ToArray();
        return await db.MarketBenchmarkObservations.AsNoTracking().Where(x => wanted.Contains(x.Id))
            .Select(x => new BenchmarkEvidence(x.Id, x.GeographicMarketId, x.CurrencyCode, x.NumericValue, x.RangeLow, x.RangeHigh,
                x.VerificationStatus, x.ResearchSource != null && x.ResearchSource.IsApproved, x.RetrievedAt, x.Metric, x.ResearchSourceId))
            .ToListAsync(ct);
    }
}

// Raw access to schema "commercial" (issue #891 stage 2). Explicit READ COMMITTED: the database triggers serialize
// issue and acceptance of one quote on a shared transaction lock and must read committed state after it.
public static class CustomQuoteOfferStore
{
    public sealed record StoredOffer(Guid Id, Guid QuoteId, int VersionNumber, Guid AdvertiserId, string OrderReference, long AmountMinor,
        string CurrencyCode, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt, string BindingDigest, string IssuedBySubject, string IdempotencyKey);

    public sealed record IssueResult(StoredOffer? Offer, bool Replay, string? RefusalCode);

    public static async Task<bool> SchemaPresentAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass('commercial.custom_quote_offers') IS NOT NULL", connection);
        return (bool)(await command.ExecuteScalarAsync(ct) ?? false);
    }

    public static async Task<int> NextVersionAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid quoteId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT coalesce(max(version_number),0)+1 FROM commercial.custom_quote_offers WHERE quote_id=@q", connection, tx);
        command.Parameters.AddWithValue("q", quoteId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    public static async Task<StoredOffer?> FindByIdempotencyAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, string subject, string key,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT " + OfferColumns + " FROM commercial.custom_quote_offers WHERE issued_by_subject=@s AND idempotency_key=@k",
            connection, tx);
        command.Parameters.AddWithValue("s", subject);
        command.Parameters.AddWithValue("k", key);
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? ReadOffer(r) : null;
    }

    public const string OfferColumns =
        "id,quote_id,version_number,advertiser_id,order_reference,amount_minor,currency_code,issued_at,expires_at,binding_digest,issued_by_subject,idempotency_key";

    // Reads one row selected with OfferColumns (in that order) starting at column 0.
    public static StoredOffer ReadOffer(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetGuid(3), r.GetString(4), r.GetInt64(5), r.GetString(6).Trim(),
            new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc)), r.GetString(9).Trim(), r.GetString(10), r.GetString(11));

    public static QuoteOffer ToQuoteOffer(StoredOffer o, string termsSha256 = "") =>
        new(o.QuoteId, o.VersionNumber, o.AdvertiserId, o.OrderReference, o.AmountMinor, o.CurrencyCode, o.IssuedAt, o.ExpiresAt, termsSha256);

    // The stored customer terms of an offer: its exact document text, returned only when it hashes to the stored digest.
    public static async Task<(string Document, string Sha256)?> ReadTermsAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid offerId,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT e->>'document', e->>'termsSha256' FROM commercial.custom_quote_offers o, jsonb_array_elements(o.cost_evidence) e
            WHERE o.id=@id AND e->>'kind'='CUSTOMER_TERMS'
            """, connection, tx);
        command.Parameters.AddWithValue("id", offerId);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct) || r.IsDBNull(0) || r.IsDBNull(1)) return null;
        var (document, sha) = (r.GetString(0), r.GetString(1));
        if (await r.ReadAsync(ct)) return null;   // exactly one terms entry
        return ControlledAiService.Hash(document) == sha ? (document, sha) : null;
    }

    // What the caller re-reads from server records INSIDE the issuing transaction, after the quote lock and the
    // source-row lock, for the version being issued.
    public sealed record IssueSource(CustomQuoteDesk.DeskComposition Composition, Guid ApprovalDecisionId, string PlanAuthor);

    // The reviewed preview digest and the issuer-input digest stored with an offer (its PROVENANCE evidence entry).
    public static async Task<(string? Preview, string? Input)> StoredReviewAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid offerId,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT e->>'previewSha256', e->>'inputSha256' FROM commercial.custom_quote_offers o, jsonb_array_elements(o.cost_evidence) e
            WHERE o.id=@id AND e->>'kind'='PROVENANCE'
            """, connection, tx);
        command.Parameters.AddWithValue("id", offerId);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return (null, null);
        return (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1));
    }

    // Issues the next version of one quote in the caller's READ COMMITTED transaction (committed here on success):
    // 1. take commercial.lock_quote, so concurrent issuances, retries and acceptances of this quote serialize;
    // 2. replay check under that lock: the same issuer and key return the stored offer ONLY when both the stored
    //    reviewed preview digest and the stored issuer-input digest equal this request's, otherwise refuse (no second
    //    write, no silent term change, even if an old preview digest is presented with changed inputs);
    // 3. the caller locks and re-reads the server-owned source (approval, current version, market, evidence) and
    //    composes for the next version; the issuer must not be the plan author; missing information or a preview
    //    that no longer matches the recomputed one refuses;
    // 4. insert; database refusals (QUOTE_*) are returned as codes.
    public static async Task<IssueResult> IssueAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid quoteId,
        Func<int, Task<IssueSource?>> loadSource, byte[] bindingKey, string issuedBySubject, string idempotencyKey,
        string expectedPreviewSha256, string requestInputSha256, CancellationToken ct)
    {
        await using (var lockQuote = new NpgsqlCommand("SELECT commercial.lock_quote(@q)", connection, tx))
        {
            lockQuote.Parameters.AddWithValue("q", quoteId);
            await lockQuote.ExecuteNonQueryAsync(ct);
        }
        var prior = await FindByIdempotencyAsync(connection, tx, issuedBySubject, idempotencyKey, ct);
        if (prior is not null)
        {
            var stored = prior.QuoteId == quoteId ? await StoredReviewAsync(connection, tx, prior.Id, ct) : (null, null);
            return string.Equals(stored.Preview, expectedPreviewSha256, StringComparison.Ordinal)
                && string.Equals(stored.Input, requestInputSha256, StringComparison.Ordinal)
                ? new IssueResult(prior, true, null) : new IssueResult(null, false, "IDEMPOTENCY_KEY_REUSED");
        }
        var version = await NextVersionAsync(connection, tx, quoteId, ct);
        var source = await loadSource(version);
        if (source is null) return new IssueResult(null, false, "QUOTE_NOT_FOUND");
        if (string.Equals(source.PlanAuthor, issuedBySubject, StringComparison.Ordinal))
            return new IssueResult(null, false, "ISSUER_MUST_DIFFER_FROM_PLAN_AUTHOR");
        var composition = source.Composition;
        if (composition.Request is null) return new IssueResult(null, false, "INFORMATION_REQUIRED");
        if (!string.Equals(composition.PreviewSha256, expectedPreviewSha256, StringComparison.Ordinal))
            return new IssueResult(null, false, "PREVIEW_CHANGED");
        if (!composition.CostEvidenceJson.Contains("\"inputSha256\":\"" + requestInputSha256 + "\"", StringComparison.Ordinal))
            return new IssueResult(null, false, "INPUT_DIGEST_MISMATCH");
        var request = composition.Request;
        var offer = QuoteBinding.Issue(request, composition.TermsSha256);
        var c = composition.Computation!;
        var digest = QuoteBinding.Digest(offer, bindingKey);
        var id = Guid.NewGuid();
        try
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO commercial.custom_quote_offers(id,quote_id,version_number,advertiser_id,order_reference,market_country,market_profile_id,
                 currency_code,subtotal_minor,margin_basis_points,margin_minor,tax_jurisdiction,tax_basis_points,tax_source_reference,tax_minor,
                 amount_minor,cost_evidence,issued_at,expires_at,binding_digest,issued_by_subject,approval_decision_id,idempotency_key)
                VALUES(@id,@q,@v,@adv,@ref,@country,@profile,@cur,@sub,@mbp,@margin,@tj,@tbp,@tsrc,@tax,@amt,@evidence,@iss,@exp,@dig,@by,@appr,@key)
                """, connection, tx);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("q", offer.QuoteId);
            insert.Parameters.AddWithValue("v", offer.VersionNumber);
            insert.Parameters.AddWithValue("adv", offer.AdvertiserId);
            insert.Parameters.AddWithValue("ref", offer.OrderReference);
            insert.Parameters.AddWithValue("country", request.Market.CountryCode);
            insert.Parameters.AddWithValue("profile", request.Market.MarketProfileId!.Value);
            insert.Parameters.AddWithValue("cur", offer.CurrencyCode);
            insert.Parameters.AddWithValue("sub", c.SubtotalMinor!.Value);
            insert.Parameters.AddWithValue("mbp", request.MarginBasisPoints);
            insert.Parameters.AddWithValue("margin", c.MarginMinor!.Value);
            insert.Parameters.AddWithValue("tj", request.Tax!.Jurisdiction);
            insert.Parameters.AddWithValue("tbp", request.Tax.RateBasisPoints);
            insert.Parameters.AddWithValue("tsrc", request.Tax.SourceReference);
            insert.Parameters.AddWithValue("tax", c.TaxMinor!.Value);
            insert.Parameters.AddWithValue("amt", offer.AmountMinor);
            insert.Parameters.Add(new NpgsqlParameter("evidence", NpgsqlDbType.Jsonb) { Value = composition.CostEvidenceJson });
            insert.Parameters.AddWithValue("iss", offer.IssuedAt.UtcDateTime);
            insert.Parameters.AddWithValue("exp", offer.ExpiresAt.UtcDateTime);
            insert.Parameters.AddWithValue("dig", digest);
            insert.Parameters.AddWithValue("by", issuedBySubject);
            insert.Parameters.AddWithValue("appr", source.ApprovalDecisionId);
            insert.Parameters.AddWithValue("key", idempotencyKey);
            await insert.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (PostgresException e) when (e.MessageText.StartsWith("QUOTE_", StringComparison.Ordinal))
        {
            return new IssueResult(null, false, e.MessageText);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return new IssueResult(null, false, "CONCURRENT_ISSUANCE");
        }
        return new IssueResult(new StoredOffer(id, offer.QuoteId, offer.VersionNumber, offer.AdvertiserId, offer.OrderReference, offer.AmountMinor,
            offer.CurrencyCode, offer.IssuedAt, offer.ExpiresAt, digest, issuedBySubject, idempotencyKey), false, null);
    }

    // Shared lock on the source placement quote row: every QuoteService change to it (revision, approval decision,
    // outcome) updates that row, so none can commit while an issuance that read it is open.
    public static async Task<bool> LockSourceQuoteAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid quoteId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM public.\"Quotes\" WHERE \"Id\"=@q FOR SHARE", connection, tx);
        command.Parameters.AddWithValue("q", quoteId);
        return await command.ExecuteScalarAsync(ct) is not null;
    }
}
