namespace Bliss.Api.Operations;

// Commercial opportunity triage, not a contract, confirmed network entitlement,
// final Economics price, booking or revenue. Affiliate fee fields are affiliate
// terms; never reinterpret FixedFee as a sponsorship or lead-generation rate.
public static class CommercialMarriageAssessment
{
    public sealed record Basis(bool CreatorVerified,bool OpportunityVerified,bool OpportunityActive,bool ProgramActive,
        bool ProgramAccessRecorded,bool NetworkAccessRecorded,bool CurrentMatchApproved,decimal? CommissionPercentage,
        decimal? AffiliateFixedFee,string? CommissionType,string? Market,string? Language,
        // Set only from the read route's own revalidated option lists: an approved
        // current single-placement Economics quote on available creator inventory,
        // or an approved current multi-placement package quote containing this match.
        bool ApprovedPlacementQuoteAvailable=false,bool ApprovedPackageQuoteAvailable=false);
    public sealed record Model(string Type,string Status,string[] MissingEvidence);
    public static Model[] Assess(Basis b)
    {
        var common=new List<string>();
        if(!b.CreatorVerified)common.Add("VERIFIED_CREATOR");
        if(!b.OpportunityVerified)common.Add("VERIFIED_OPPORTUNITY");
        if(!b.OpportunityActive||!b.ProgramActive)common.Add("ACTIVE_OPPORTUNITY_AND_PROGRAM");
        if(!b.CurrentMatchApproved)common.Add("CURRENT_APPROVED_MATCH");
        if(string.IsNullOrWhiteSpace(b.Market)||string.IsNullOrWhiteSpace(b.Language))common.Add("MARKET_AND_LANGUAGE");
        var affiliate=new List<string>();
        if(!b.ProgramAccessRecorded)affiliate.Add("APPROVED_PROGRAM_ACCESS");
        if(!b.NetworkAccessRecorded)affiliate.Add("APPROVED_NETWORK_ACCESS");
        var percentageTerms=b.CommissionType=="PERCENTAGE"&&b.CommissionPercentage is >0 and <=100&&(b.AffiliateFixedFee is null or 0m);
        var fixedFeeTerms=b.CommissionType=="FIXED"&&b.AffiliateFixedFee is >0;
        if(!percentageTerms&&!fixedFeeTerms)affiliate.Add("RECORDED_AFFILIATE_TERMS");
        if(fixedFeeTerms)affiliate.Add("FIXED_FEE_CURRENCY_AND_TAX_BASIS");
        affiliate.Add("CURRENT_PROGRAM_TERMS_AND_ATTRIBUTION_REVIEW");
        Model Build(string type,IEnumerable<string> specific,bool candidate=false)
        {
            var missing=common.Concat(specific).Distinct(StringComparer.Ordinal).ToArray();
            return new(type,common.Count==0&&candidate?"PROPOSAL_RESEARCH_CANDIDATE":"EVIDENCE_REQUIRED",missing);
        }
        var affiliateCandidate=b.ProgramAccessRecorded&&b.NetworkAccessRecorded&&percentageTerms;
        // The approved Economics quote is the independent fixed advertising fee;
        // it is never derived from affiliate terms.
        string[] sponsored=b.ApprovedPlacementQuoteAvailable?["COMMERCIAL_SCOPE_AND_EVIDENCE_REVIEW"]
            :["INDEPENDENT_FIXED_ADVERTISING_FEE","ECONOMICS_QUOTE_AND_AVAILABLE_INVENTORY"];
        string[] fleet=b.ApprovedPackageQuoteAvailable?["MULTIPLE_COMPATIBLE_CREATORS","MARKET_AND_INVENTORY_PLAN"]
            :["MULTIPLE_COMPATIBLE_CREATORS","MARKET_AND_INVENTORY_PLAN","ECONOMICS_PACKAGE_QUOTE"];
        return [
            Build("AFFILIATE_PARTNERSHIP",affiliate,affiliateCandidate),
            Build("SPONSORED_PARTNERSHIP",sponsored,b.ApprovedPlacementQuoteAvailable),
            Build("HYBRID_PARTNERSHIP",affiliate.Concat(sponsored),b.ApprovedPlacementQuoteAvailable&&affiliateCandidate),
            Build("LEAD_GENERATION_PARTNERSHIP",["VERIFIED_PAYABLE_LEAD_DEFINITION","RATE_AND_ATTRIBUTION_TERMS","PERMITTED_COLLECTION_METHOD"]),
            // Distinct creators and the plan are reviewed at POST; stays evidence-required.
            Build("FLEET_PARTNERSHIP",fleet)
        ];
    }
}
