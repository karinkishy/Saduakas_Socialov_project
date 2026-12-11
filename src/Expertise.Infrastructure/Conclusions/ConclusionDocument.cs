using System.Text.Encodings.Web;
using System.Text.Json;
using Expertise.Domain.Cases;
using Expertise.Domain.Conclusions;
using Expertise.Domain.Remarks;

namespace Expertise.Infrastructure.Conclusions;

public record ConclusionSectionLine(string Code, string Name, string Expert, int Remarks);

/// <summary>
/// Содержимое заключения, которое «замораживается» и подписывается.
/// В него входят реквизиты проекта и сторон — поэтому подпись подтверждает и их.
/// </summary>
public record ConclusionSnapshot(
    string DocumentType,
    Guid ConclusionId,
    int Version,
    string RegistrationNumber,
    Guid ProjectId,
    string ProjectName,
    string ObjectAddress,
    string Stage,
    string ExpertiseType,
    string Customer,
    string CustomerBin,
    string Designer,
    string ExpertOrganization,
    string ExpertOrganizationBin,
    string GroupLead,
    string Result,
    string Text,
    IReadOnlyList<ConclusionSectionLine> Sections,
    DateTime FrozenAtUtc);

public static class ConclusionDocument
{
    public const string DocumentType = "НЦИС-КВЭ/Заключение/1.0";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        // Кириллица остаётся читаемой, а не превращается в Ж...
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Проверка обязательных реквизитов перед направлением на подписание (п. 5.4 ТЗ).
    /// Возвращает список того, чего не хватает; пустой список — всё в порядке.
    /// </summary>
    public static List<string> ValidateRequisites(ExpertCase c, Conclusion conclusion)
    {
        var errors = new List<string>();
        var p = c.Project;

        if (p is null) { errors.Add("Не загружены сведения о проекте."); return errors; }
        if (string.IsNullOrWhiteSpace(p.Name)) errors.Add("Не указано наименование объекта.");
        if (string.IsNullOrWhiteSpace(p.ObjectAddress)) errors.Add("Не указано местоположение объекта.");
        if (string.IsNullOrWhiteSpace(p.CustomerOrganization?.Bin)) errors.Add("Не указан БИН заказчика.");
        if (string.IsNullOrWhiteSpace(p.ExpertOrganization?.Bin)) errors.Add("Не указан БИН экспертной организации.");
        if (c.GroupLeadUserId is null) errors.Add("Не назначен руководитель экспертной группы.");
        if (c.Status != CaseStatus.ConclusionPreparation) errors.Add("Дело не на этапе подготовки заключения.");

        var notClosed = c.Sections.Where(s => s.Status != SectionStatus.Closed).Select(s => s.Code).ToList();
        if (notClosed.Count > 0) errors.Add($"Не закрыты разделы: {string.Join(", ", notClosed)}.");

        if (conclusion.Text.Length < 100)
            errors.Add("Текст заключения слишком короткий (нужно не менее 100 символов).");

        if (conclusion.Result == ConclusionResult.Negative &&
            !c.Remarks.Any(r => r.Category == RemarkCategory.Critical))
            errors.Add("Отрицательное заключение должно опираться хотя бы на одно критическое замечание.");

        return errors;
    }

    /// <summary>Собрать снимок документа в виде JSON. Подписывается ровно эта строка.</summary>
    public static string BuildSnapshot(ExpertCase c, Conclusion conclusion,
        IReadOnlyDictionary<Guid, string> userNames, DateTime frozenAtUtc)
    {
        var p = c.Project!;
        string Name(Guid? id) => id is { } g && userNames.TryGetValue(g, out var n) ? n : "—";

        var snapshot = new ConclusionSnapshot(
            DocumentType,
            conclusion.Id,
            conclusion.VersionNumber,
            p.RegistrationNumber,
            p.Id,
            p.Name,
            p.ObjectAddress,
            DisplayName(p.Stage),
            DisplayName(p.ExpertiseType),
            p.CustomerOrganization!.Name,
            p.CustomerOrganization.Bin,
            p.DesignerName ?? "—",
            p.ExpertOrganization!.Name,
            p.ExpertOrganization.Bin,
            Name(c.GroupLeadUserId),
            DisplayName(conclusion.Result),
            conclusion.Text,
            c.Sections.OrderBy(s => s.Code)
                .Select(s => new ConclusionSectionLine(s.Code, s.Name, Name(s.ExpertUserId),
                    c.Remarks.Count(r => r.CaseSectionId == s.Id && r.IsVisibleToCustomer)))
                .ToList(),
            frozenAtUtc);

        return JsonSerializer.Serialize(snapshot, Json);
    }

    public static ConclusionSnapshot? Parse(string? snapshot) =>
        snapshot is null ? null : JsonSerializer.Deserialize<ConclusionSnapshot>(snapshot, Json);

    /// <summary>Черновой текст, который руководитель группы потом редактирует.</summary>
    public static string DraftText(ExpertCase c, IReadOnlyDictionary<Guid, string> userNames)
    {
        var p = c.Project!;
        var remarks = c.Remarks.Where(r => r.IsVisibleToCustomer).ToList();
        string Name(Guid? id) => id is { } g && userNames.TryGetValue(g, out var n) ? n : "—";

        var lines = new List<string>
        {
            $"Объект: {p.Name}, {p.ObjectAddress}.",
            $"Стадия: {DisplayName(p.Stage)}. Вид экспертизы: {DisplayName(p.ExpertiseType)}.",
            "",
            "Экспертиза проведена по разделам:"
        };
        lines.AddRange(c.Sections.OrderBy(s => s.Code).Select(s =>
            $"— {s.Code} «{s.Name}» — {Name(s.ExpertUserId)}; замечаний: {remarks.Count(r => r.CaseSectionId == s.Id)}."));
        lines.Add("");
        lines.Add(remarks.Count == 0
            ? "Замечаний к проектной документации не выявлено."
            : $"Всего выдано замечаний: {remarks.Count}, из них критических: {remarks.Count(r => r.Category == RemarkCategory.Critical)}. " +
              "Все замечания устранены заказчиком и закрыты экспертами.");
        lines.Add("");
        lines.Add("Вывод: проектная документация соответствует требованиям нормативных документов " +
                  "и рекомендуется к утверждению.");
        return string.Join(Environment.NewLine, lines);
    }

    private static string DisplayName(Enum value) =>
        value.GetType().GetField(value.ToString())?
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.DisplayAttribute), false)
            .OfType<System.ComponentModel.DataAnnotations.DisplayAttribute>().FirstOrDefault()?.Name
        ?? value.ToString();
}
