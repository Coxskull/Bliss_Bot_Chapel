using System.Data;
using System.Globalization;
using System.Text.Json;
using Bliss.Api.Controllers;
using Bliss.Domain.Commercial;
using Bliss.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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

    public static bool DeskEnabled(IConfiguration config) => config.GetValue<bool>(EnabledKey);
    public static bool IssuanceEnabled(IConfiguration config) => DeskEnabled(config) && config.GetValue<bool>(IssuanceEnabledKey);

    public static byte[]? BindingKey(IConfiguration config)
    {
        var value = config[BindingKeySetting];
        if (string.IsNullOrWhiteSpace(value)) return null;
        try { var key = Convert.FromBase64String(value.Trim()); return key.Length >= 32 ? key : null; }
        catch (FormatException) { return null; }
    }

    public sealed record DeskLine(Guid LineItemId, Guid RateRecommendationId, string Description, decimal LineAmount,
        string CurrencyCode, bool EvidenceCurrent);

    // Everything the composer reads, loaded from server records (see LoadAsync). No field comes from the client.
    public sealed record DeskSnapshot(
        Guid QuoteId, string QuoteStatus, string QuoteSource, Guid? VersionId, string VersionCurrency, string VersionAuthor,
        Guid? ApprovalDecisionId, string? ApprovalDecision, Guid? ApprovalVersionId,
        Guid? AdvertiserId, string? OpportunityCountry,
        Guid? MarketId, string? MarketCountry, string? MarketCurrency, bool MarketActive,
        Guid? MarketProfileId, string? MarketProfileVerification, DateTime? MarketProfileEffectiveAt,
        IReadOnlyList<DeskLine> Lines);

    // Staff decisions only: no amount, currency, timestamp or identity.
    public sealed record DeskInput(int MarginBasisPoints, string? TaxJurisdiction, int TaxBasisPoints, string? TaxSourceReference,
        bool TaxVerified, int ValidDays);

    public sealed record DeskComposition(IReadOnlyList<string> Missing, CustomQuoteRequest? Request, QuoteComputation? Computation,
        string PreviewSha256, string CostEvidenceJson);

    public static string OrderReference(Guid quoteId, int offerVersion) =>
        "AQ-" + quoteId.ToString("N")[..12].ToUpperInvariant() + "-V" + offerVersion.ToString(CultureInfo.InvariantCulture);

    // Exact conversion of a stored decimal amount to ISO 4217 minor units; refuses (never rounds) a fractional result.
    public static bool TryMinorUnits(decimal amount, string? currencyCode, out long minor)
    {
        minor = 0;
        if (!Iso4217.TryExponent(currencyCode, out var exponent) || amount <= 0) return false;
        var scaled = amount;
        for (var i = 0; i < exponent; i++) scaled *= 10m;
        if (scaled != decimal.Truncate(scaled) || scaled > long.MaxValue) return false;
        minor = (long)scaled;
        return true;
    }

    public static DeskComposition Compose(DeskSnapshot s, DeskInput input, int offerVersion, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(input);
        var missing = new List<string>();
        if (s.QuoteSource != StaffPlacementQuoteController.Source || s.QuoteStatus != "APPROVED" || s.VersionId is null
            || s.ApprovalDecision != "APPROVED" || s.ApprovalVersionId != s.VersionId || s.ApprovalDecisionId is null)
            missing.Add("APPROVED_PLACEMENT_QUOTE_REQUIRED");
        if (s.AdvertiserId is null || s.AdvertiserId == Guid.Empty) missing.Add("ADVERTISER_IDENTITY_REQUIRED");
        if (s.MarketId is null || !s.MarketActive) missing.Add("ACTIVE_MARKET_REQUIRED");
        else if (!string.Equals(s.MarketCountry, s.OpportunityCountry, StringComparison.Ordinal)) missing.Add("MARKET_COUNTRY_MISMATCH");
        if (!input.TaxVerified) missing.Add("TAX_BASIS_STAFF_VERIFICATION_REQUIRED");
        if (input.ValidDays is < 1 or > MaximumValidDays) missing.Add("VALIDITY_PERIOD_REQUIRED");

        var costs = new List<CostLine>();
        var evidence = new List<object>();
        for (var i = 0; i < s.Lines.Count; i++)
        {
            var line = s.Lines[i];
            if (!TryMinorUnits(line.LineAmount, line.CurrencyCode, out var minor)) { missing.Add($"COST_AMOUNT_NOT_EXACT_MINOR_UNITS:{i}"); continue; }
            costs.Add(new CostLine("CREATOR_PLACEMENT", line.Description, minor, line.CurrencyCode,
                "rate-recommendation:" + line.RateRecommendationId.ToString("D"), line.EvidenceCurrent));
            evidence.Add(new { kind = "CREATOR_PLACEMENT", lineItemId = line.LineItemId, rateRecommendationId = line.RateRecommendationId,
                amountMinor = minor, currency = line.CurrencyCode, evidenceCurrent = line.EvidenceCurrent });
        }

        var market = new MarketEvidence(s.MarketCountry ?? string.Empty, s.MarketCurrency ?? string.Empty, s.MarketProfileId,
            s.MarketProfileId is null ? EvidenceStatus.Missing
                : s.MarketProfileVerification == "VERIFIED" ? EvidenceStatus.Verified : EvidenceStatus.Unverified,
            s.MarketProfileEffectiveAt is DateTime e ? (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(e, DateTimeKind.Utc)) : null);
        var tax = new TaxBasis(input.TaxJurisdiction?.Trim() ?? string.Empty, input.TaxBasisPoints, input.TaxSourceReference?.Trim() ?? string.Empty,
            input.TaxVerified);
        var request = new CustomQuoteRequest(s.QuoteId, offerVersion, s.AdvertiserId ?? Guid.Empty, OrderReference(s.QuoteId, offerVersion),
            market, s.VersionCurrency, costs, input.MarginBasisPoints, tax, null, QuoteBinding.WholeSeconds(now),
            TimeSpan.FromDays(Math.Clamp(input.ValidDays, 0, MaximumValidDays + 1)));
        var computation = CustomQuoteCalculator.Compute(request);
        foreach (var code in computation.Missing) if (!missing.Contains(code, StringComparer.Ordinal)) missing.Add(code);

        // What the issuing staff member confirms. Recomputed from current records at issuance; timestamps excluded.
        var preview = ControlledAiService.Hash(JsonSerializer.Serialize(new
        {
            schema = "alpha.custom-quote-preview/v1", quoteId = s.QuoteId, offerVersion, sourceQuoteVersionId = s.VersionId,
            approvalDecisionId = s.ApprovalDecisionId, advertiserId = s.AdvertiserId, currency = s.VersionCurrency,
            marketId = s.MarketId, marketProfileId = s.MarketProfileId,
            costs = costs.Select(c => new { c.EvidenceReference, c.AmountMinor, c.Verified }),
            margin = input.MarginBasisPoints, taxJurisdiction = tax.Jurisdiction, taxBasisPoints = tax.RateBasisPoints,
            taxSource = tax.SourceReference, taxVerified = tax.Verified, validDays = input.ValidDays,
            total = computation.TotalMinor
        }));
        var costEvidence = JsonSerializer.Serialize(evidence.Select(x => (object)x).Append(new
        {
            kind = "PROVENANCE", sourceQuoteVersionId = s.VersionId, approvalDecisionId = s.ApprovalDecisionId, marketId = s.MarketId,
            marketProfileId = s.MarketProfileId, previewSha256 = preview
        }));
        return new DeskComposition(missing, missing.Count == 0 ? request : null, computation, preview, costEvidence);
    }

    public static async Task<DeskSnapshot?> LoadAsync(BlissDbContext db, Guid quoteId, DateTime now, CancellationToken ct)
    {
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
        return new DeskSnapshot(q.Id, q.Status, q.SourceSystem, v?.Id, v?.CurrencyCode ?? string.Empty, v?.CreatedBy ?? string.Empty,
            approval?.Id, approval?.Decision, approval?.QuoteVersionId,
            q.AdvertiserOpportunity?.AdvertiserProgram?.AdvertiserId, q.AdvertiserOpportunity?.MarketCountryCode,
            market?.Id, market?.CountryCode, market?.CurrencyCode, market?.IsActive == true,
            profile?.Id, profile?.VerificationStatus, profile?.EffectiveAt,
            lines.Select(l => new DeskLine(l.Id, l.RateRecommendationId, l.Description, l.LineAmount, l.CurrencyCode,
                l.RateRecommendation.SourceSystem == StaffPlacementQuoteController.Source
                && l.RateRecommendation.ConfidenceLevel != "UNKNOWN"
                && StaffPlacementQuoteController.Fresh(l.RateRecommendation, now))).ToList());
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
        await using var command = new NpgsqlCommand("""
            SELECT id,quote_id,version_number,advertiser_id,order_reference,amount_minor,currency_code,issued_at,expires_at,binding_digest,
                   issued_by_subject,idempotency_key
            FROM commercial.custom_quote_offers WHERE issued_by_subject=@s AND idempotency_key=@k
            """, connection, tx);
        command.Parameters.AddWithValue("s", subject);
        command.Parameters.AddWithValue("k", key);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new StoredOffer(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetGuid(3), r.GetString(4), r.GetInt64(5), r.GetString(6).Trim(),
            new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc)), r.GetString(9).Trim(), r.GetString(10), r.GetString(11));
    }

    // What the caller re-reads from server records INSIDE the issuing transaction, after the quote lock and the
    // source-row lock, for the version being issued.
    public sealed record IssueSource(CustomQuoteDesk.DeskComposition Composition, Guid ApprovalDecisionId, string PlanAuthor);

    public static async Task<string?> StoredPreviewAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid offerId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT e->>'previewSha256' FROM commercial.custom_quote_offers o, jsonb_array_elements(o.cost_evidence) e
            WHERE o.id=@id AND e->>'kind'='PROVENANCE'
            """, connection, tx);
        command.Parameters.AddWithValue("id", offerId);
        return (await command.ExecuteScalarAsync(ct)) as string;
    }

    // Issues the next version of one quote in the caller's READ COMMITTED transaction (committed here on success):
    // 1. take commercial.lock_quote, so concurrent issuances, retries and acceptances of this quote serialize;
    // 2. replay check under that lock: the same issuer and key return the stored offer ONLY when the stored reviewed
    //    preview digest equals this request's, otherwise refuse (no second write, no silent term change);
    // 3. the caller locks and re-reads the server-owned source (approval, current version, market, evidence) and
    //    composes for the next version; the issuer must not be the plan author; missing information or a preview
    //    that no longer matches the recomputed one refuses;
    // 4. insert; database refusals (QUOTE_*) are returned as codes.
    public static async Task<IssueResult> IssueAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid quoteId,
        Func<int, Task<IssueSource?>> loadSource, byte[] bindingKey, string issuedBySubject, string idempotencyKey,
        string expectedPreviewSha256, CancellationToken ct)
    {
        await using (var lockQuote = new NpgsqlCommand("SELECT commercial.lock_quote(@q)", connection, tx))
        {
            lockQuote.Parameters.AddWithValue("q", quoteId);
            await lockQuote.ExecuteNonQueryAsync(ct);
        }
        var prior = await FindByIdempotencyAsync(connection, tx, issuedBySubject, idempotencyKey, ct);
        if (prior is not null)
            return prior.QuoteId == quoteId
                && string.Equals(await StoredPreviewAsync(connection, tx, prior.Id, ct), expectedPreviewSha256, StringComparison.Ordinal)
                ? new IssueResult(prior, true, null) : new IssueResult(null, false, "IDEMPOTENCY_KEY_REUSED");
        var version = await NextVersionAsync(connection, tx, quoteId, ct);
        var source = await loadSource(version);
        if (source is null) return new IssueResult(null, false, "QUOTE_NOT_FOUND");
        if (string.Equals(source.PlanAuthor, issuedBySubject, StringComparison.Ordinal))
            return new IssueResult(null, false, "ISSUER_MUST_DIFFER_FROM_PLAN_AUTHOR");
        var composition = source.Composition;
        if (composition.Request is null) return new IssueResult(null, false, "INFORMATION_REQUIRED");
        if (!string.Equals(composition.PreviewSha256, expectedPreviewSha256, StringComparison.Ordinal))
            return new IssueResult(null, false, "PREVIEW_CHANGED");
        var request = composition.Request;
        var offer = QuoteBinding.Issue(request);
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
