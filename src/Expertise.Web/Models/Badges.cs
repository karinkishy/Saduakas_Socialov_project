using Expertise.Domain.Cases;
using Expertise.Domain.Chat;
using Expertise.Domain.Contracts;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Integration;
using Expertise.Domain.Projects;
using Expertise.Domain.Remarks;

namespace Expertise.Web.Models;

/// <summary>Цвет «бейджа» статуса (классы Bootstrap).</summary>
public static class Badges
{
    public static string For(ProjectStatus s) => s switch
    {
        ProjectStatus.Draft => "text-bg-secondary",
        ProjectStatus.Submitted => "text-bg-primary",
        ProjectStatus.ReturnedForCompletion => "text-bg-warning",
        ProjectStatus.Accepted => "text-bg-success",
        _ => "text-bg-light"
    };

    public static string For(SectionStatus s) => s switch
    {
        SectionStatus.NotAssigned => "text-bg-light border",
        SectionStatus.InReview => "text-bg-info",
        SectionStatus.Closed => "text-bg-success",
        _ => "text-bg-light"
    };

    public static string For(CaseStatus s) => s switch
    {
        CaseStatus.TeamForming => "text-bg-secondary",
        CaseStatus.InReview => "text-bg-info",
        CaseStatus.ConclusionPreparation => "text-bg-primary",
        CaseStatus.Signed or CaseStatus.SentToPortal or CaseStatus.Closed => "text-bg-success",
        _ => "text-bg-light"
    };

    public static string For(RemarkStatus s) => s switch
    {
        RemarkStatus.Prepared => "text-bg-light border",
        RemarkStatus.Sent => "text-bg-primary",
        RemarkStatus.ResponseReceived => "text-bg-warning",
        RemarkStatus.Accepted => "text-bg-success",
        RemarkStatus.Rejected => "text-bg-danger",
        RemarkStatus.Closed => "text-bg-secondary",
        _ => "text-bg-light"
    };

    public static string For(RemarkCategory c) => c switch
    {
        RemarkCategory.Critical => "text-bg-danger",
        RemarkCategory.Significant => "text-bg-warning",
        _ => "text-bg-light border"
    };

    public static string For(ConclusionStatus s) => s switch
    {
        ConclusionStatus.Draft => "text-bg-secondary",
        ConclusionStatus.OnSigning => "text-bg-warning",
        ConclusionStatus.Signed => "text-bg-success",
        ConclusionStatus.Superseded => "text-bg-light border",
        _ => "text-bg-light"
    };

    public static string For(ConclusionResult r) =>
        r == ConclusionResult.Positive ? "text-bg-success" : "text-bg-danger";

    public static string For(PortalMessageStatus s) => s switch
    {
        PortalMessageStatus.Pending => "text-bg-warning",
        PortalMessageStatus.Delivered => "text-bg-success",
        PortalMessageStatus.Failed => "text-bg-danger",
        _ => "text-bg-light"
    };

    public static string For(SupportStatus s) => s switch
    {
        SupportStatus.New => "text-bg-warning",
        SupportStatus.InProgress => "text-bg-primary",
        SupportStatus.Resolved => "text-bg-success",
        _ => "text-bg-secondary"
    };

    public static string For(ContractStatus s) => s switch
    {
        ContractStatus.Draft => "text-bg-secondary",
        ContractStatus.OnSigning => "text-bg-warning",
        _ => "text-bg-success"
    };
}
