namespace Bliss.Api.Security;

public sealed class BlissAuthenticationOptions
{
    public const string SectionName = "Authentication";
    public const string AdvertiserSelfServiceMarkerClaimType = "bliss_advertiser_self_service";

    public bool Enabled { get; set; }
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public bool SupabaseEnabled { get; set; }
    public string SupabasePublishableKey { get; set; } = string.Empty;
    // Explicit issuer subjects, never emails or user-editable metadata.
    // Empty means no one can complete initial test login.
    public string[] ApprovedTestSubjects { get; set; } = [];
    public string NameClaimType { get; set; } = "name";
    public string RoleClaimType { get; set; } = "roles";
    public string ViewerRole { get; set; } = "bliss.viewer";
    public string OperatorRole { get; set; } = "bliss.operator";
    public string ReviewerRole { get; set; } = "bliss.reviewer";
    public string AdminRole { get; set; } = "bliss.admin";
    public string AdvertiserRole { get; set; } = "bliss.advertiser";
    // Task #4: creator accounts are disabled until approved identity and
    // recovery/ingress release gates are separately accepted. Never infer
    // these values from a public interest record or CRM contact.
    public bool CreatorSelfServiceRequested { get; set; }
    // Separate read-only, owner-scoped inventory capability. Never grants booking.
    public bool CreatorInventoryReadbackRequested { get; set; }
    // Separate, default-off withdrawal only. Never authorizes new bookings.
    public bool CreatorInventoryPauseRequested { get; set; }
    public bool CreatorInventoryDraftRequested { get; set; }
    public bool CreatorInventoryOperatorReviewRequested { get; set; }
    public bool CreatorCampaignInvitationRequested { get; set; }
    public bool CreatorCompensationProposalRequested { get; set; }
    public bool CreatorAgreementEvidenceRequested { get; set; }
    public bool CreatorAllocationHistoryRequested { get; set; }
    public bool CreatorSettlementEvidenceRequested { get; set; }
    public bool CreatorPayableReviewRequested { get; set; }
    public bool CreatorSettlementExceptionRequested { get; set; }
    public bool CreatorFulfillmentManifestRequested { get; set; }
    public bool CreatorFactorySubmissionRequested { get; set; }
    public bool CreatorFactoryArtworkRequested { get; set; }
    public bool CreatorFactoryArtworkTransferRequested { get; set; }
    public bool CreatorFactoryVisualReviewRequested { get; set; }
    public string CreatorRole { get; set; } = "bliss.creator";
    public string CreatorIdClaimType { get; set; } = "bliss_creator_id";
    // Explicit approved OIDC subject IDs, not editable email or form IDs.
    // Keep disjoint from ApprovedTestSubjects; empty means no creator login.
    public string[] ApprovedCreatorSubjects { get; set; } = [];

    // Advertiser-only self-service stays off until identity-to-business
    // verification and hosted recovery/ingress checks are accepted.
    public bool AdvertiserSelfServiceRequested { get; set; }
    // Narrow application-owned authorization of the read-only profile, based on
    // a verified registration identity and an ACTIVE receipt-bound membership.
    // Does not mint roles, change issuer metadata or open other business APIs.
    public bool AdvertiserMembershipSelfServiceRequested { get; set; }
    // Independent customer DRAFT intake gate; never enables campaign execution.
    public bool AdvertiserCampaignDraftsRequested { get; set; }
    // Read-only, no-cost creative/Factory QA preview; never permits provider calls.
    public bool AdvertiserCreativeHandoffPreviewRequested { get; set; }
    // Customer consent for exact prepared recipe; never authorizes payment or dispatch.
    public bool AdvertiserCreativeProviderConsentRequested { get; set; }
    // Separate private customer artwork review, never releases paid delivery or campaigns.
    public bool AdvertiserCreativeArtworkRequested { get; set; }
    // T03: paid Starter preview/approve and status also require that the latest staff PASS was recorded with applicable staff
    // market evidence bound to it (or research exactly not required). OFF by default: enabling it is an explicit commercial decision.
    public bool StarterGeographyEvidenceRequested { get; set; }
    // Separate staff-only no-call readiness lane. Never enables a worker or submission.
    public bool StaffCreativeReadinessRequested { get; set; }
    // Explicit staff preparation writes only; no AI calls or queue submission.
    public bool StaffCreativePreparationRequested { get; set; }
    public string[] ApprovedAdvertiserSubjects { get; set; } = [];
    // Verified Supabase identities with no trusted roles may enter only the
    // registration endpoint while this is explicitly enabled. It is OFF by default.
    public bool AdvertiserRegistrationRequested { get; set; }
    // Explicit human review lane; never enables issuer provisioning.
    public bool AdvertiserOperatorReviewRequested { get; set; }
    // Separate manual payment-to-order reconciliation; never authorizes release.
    public bool StarterPaymentReconciliationRequested { get; set; }
    public bool StarterArtworkDeliveryRequested { get; set; }
    public bool StarterServiceOfferRequested { get; set; }
    // Issue #891: retired by default. Refuses only NEW fixed-price offers, acceptances and checkout instructions;
    // historical records, replays, recovery, receipts and reconciliation are unchanged. Rollback: set false.
    public bool LegacyStarterIssuanceRetired { get; set; } = true;
    public bool StarterCheckoutInstructionsRequested { get; set; }
    public string[] ApprovedRegistrationOperatorSubjects { get; set; } = [];
    // Separate fail-closed account privacy case switch. Never inferred from registration
    // or self-service enrollment, and must stay OFF until hosted human handling is accepted.
    public bool AdvertiserPrivacyRequestsRequested { get; set; }
    // Explicit single-operator or small staff allowlist for pending privacy cases.
    // Empty by default: operator queues and ACK are inaccessible until verified.
    public string[] ApprovedPrivacyOperatorSubjects { get; set; } = [];
    public const string AdvertiserRegistrationPendingMarkerClaimType = "bliss_advertiser_registration_pending";
    // Creator registration is a separate, no-role Supabase identity lane.
    // Like advertiser registration, it creates no verified creator authority.
    public bool CreatorRegistrationRequested { get; set; }
    public bool CreatorOperatorReviewRequested { get; set; }
    public bool CreatorAuthorityVerificationRequested { get; set; }
    public const string CreatorRegistrationPendingMarkerClaimType = "bliss_creator_registration_pending";

    // Requires explicit issuer configuration; defaults cannot enable visitor
    // claims as trusted evidence of historic conversation ownership.
    public string AskAlphaVisitorRole { get; set; } = "bliss.ask_alpha_visitor";
    public string AskAlphaVisitorSessionClaimType { get; set; } = "ask_alpha_session_id";
    public string AskAlphaVisitorIssuer { get; set; } = string.Empty;
    // Off in every environment unless approved independently. This flag
    // enables only a *prerequisite check*, never a visitor registration route.
    public bool AskAlphaVisitorEnrollmentRequested { get; set; }


    public string AdvertiserIdClaimType { get; set; } = "advertiser_id";
    // A reviewer needs an issuer-assigned workspace scope. Each claim value
    // must be one workspace UUID; multiple assignments use repeated claims.
    public string ReviewerWorkspaceClaimType { get; set; } = "bliss_review_workspace_id";
}
