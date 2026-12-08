namespace Bliss.Domain.WeddingPlanner;

public static class WeddingPlannerStatuses
{
    public const string Active = "ACTIVE";
    // AGM-015 T02: the single internal Academy assessment workspace. Deliberately NOT "ACTIVE": every commercial path
    // (offers, quotes, proposals, starter checkout, paid image consent, placement, operator review, allocation) requires an
    // ACTIVE primary workspace, so this tenant can never enter outreach, billing, dispatch or fulfillment.
    public const string InternalAssessment = "INTERNAL_ASSESSMENT";
    public const string Open = "OPEN";
    public const string RecommendationReady = "RECOMMENDATION_READY";
}

public static class WeddingPlannerActorTypes
{
    public const string Advertiser = "ADVERTISER";
    public const string Operator = "OPERATOR";
    public const string System = "SYSTEM";
}

public static class WeddingPlannerAuditActions
{
    public const string WorkspaceOpened = "WORKSPACE_OPENED";
    public const string SessionCreated = "SESSION_CREATED";
    public const string MessageAppended = "MESSAGE_APPENDED";
    public const string EconomicsRecommendationRequested = "ECONOMICS_RECOMMENDATION_REQUESTED";
    public const string CreativeDecided = "CREATIVE_DECIDED";
    public const string AccessDenied = "ACCESS_DENIED";
}

public static class WeddingPlannerOutcomes
{
    public const string Created = "CREATED";
    public const string Replayed = "REPLAYED";
    public const string Appended = "APPENDED";
    public const string RecommendationReady = "RECOMMENDATION_READY";
    public const string Denied = "DENIED";
}
