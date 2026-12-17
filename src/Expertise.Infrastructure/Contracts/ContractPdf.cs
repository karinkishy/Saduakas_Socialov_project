using Expertise.Domain.Contracts;
using Expertise.Domain.Projects;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Expertise.Infrastructure.Contracts;

/// <summary>
/// PDF договора (QuestPDF, лицензия Community). Порядок строго такой: казахская редакция,
/// затем русская (с новой страницы), затем — по желанию — лист сведений об ЭЦП.
/// </summary>
public static class ContractPdf
{
    /// <summary>
    /// Шрифты с казахскими буквами (ә ғ қ ң ө ұ ү һ і). Берётся первый найденный в системе;
    /// на сервере без них положите TTF-файл в папку Contracts:FontsPath (например, PT Serif).
    /// </summary>
    public const string FontFamily = "ContractSerif";

    private static readonly Color Ink = Color.FromHex("#1A183F");
    private static readonly Color Muted = Color.FromHex("#5B5A7A");
    private static readonly Color Line = Color.FromHex("#C9C6F0");
    private static readonly TimeSpan Astana = TimeSpan.FromHours(5);

    private static readonly object InitLock = new();
    private static bool _initialized;

    /// <summary>Где искать шрифты с кириллицей и казахскими буквами, если их нет в папке приложения.</summary>
    private static readonly (string Dir, string Pattern)[] SystemFonts =
    [
        ("/System/Library/Fonts/Supplemental", "Times New Roman*.ttf"),   // macOS
        (@"C:\Windows\Fonts", "times*.ttf"),                              // Windows
        ("/usr/share/fonts", "PTSerif*.ttf"),                              // Linux: fonts-paratype
        ("/usr/share/fonts", "LiberationSerif*.ttf"),                      // Linux: fonts-liberation
        ("/usr/share/fonts", "DejaVuSerif*.ttf"),                          // Linux: fonts-dejavu
        ("/usr/share/fonts", "NotoSerif-*.ttf")
    ];

    public static void Configure(string? fontsDirectory)
    {
        lock (InitLock)
        {
            if (_initialized)
                return;
            QuestPDF.Settings.License = LicenseType.Community;
            QuestPDF.Settings.UseEnvironmentFonts = false; // только явно зарегистрированные — результат одинаков везде

            // Берём ПЕРВЫЙ подходящий набор (папка приложения, затем системные) и регистрируем его под
            // единым именем: так текст договора выглядит одинаково и не смешивает разные шрифты.
            var files = new List<string>();
            if (fontsDirectory is not null && Directory.Exists(fontsDirectory))
                files.AddRange(Directory.EnumerateFiles(fontsDirectory)
                    .Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)));
            foreach (var (dir, pattern) in SystemFonts)
            {
                if (files.Count > 0) break;
                if (!Directory.Exists(dir)) continue;
                try { files.AddRange(Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories)); }
                catch (UnauthorizedAccessException) { }
            }
            if (files.Count == 0)
                throw new InvalidOperationException(
                    "Не найден шрифт с казахскими буквами для PDF договора. Положите TTF (например, PT Serif) в папку Contracts:FontsPath.");

            foreach (var file in files.Distinct())
            {
                using var stream = File.OpenRead(file);
                FontManager.RegisterFontWithCustomName(FontFamily, stream);
            }
            _initialized = true;
        }
    }

    /// <param name="signatures">null — исходный документ для подписания; иначе добавляется лист сведений об ЭЦП.</param>
    public static byte[] Render(Contract contract, Project project, IReadOnlyList<ContractSignature>? signatures = null)
    {
        Configure(null);
        var texts = ContractText.Build(contract, project);
        var draft = contract.ContractDate is null;

        return Document.Create(doc =>
        {
            foreach (var text in texts)
                doc.Page(page => ContractPage(page, contract, text, draft));
            if (signatures is not null)
                doc.Page(page => SignaturesPage(page, contract, signatures));
        })
        .WithMetadata(new DocumentMetadata
        {
            Title = $"Шарт / Договор № {contract.Number}",
            Subject = project.Name,
            Author = contract.Executor.NameRu,
            Creator = "НЦИС-КВЭ",
            Producer = "НЦИС-КВЭ (QuestPDF)",
            CreationDate = contract.CreatedAt,
            ModifiedDate = contract.CreatedAt
        })
        .GeneratePdf();
    }

    private static void Setup(PageDescriptor page)
    {
        page.Size(PageSizes.A4);
        page.MarginVertical(1.6f, Unit.Centimetre);
        page.MarginLeft(2.5f, Unit.Centimetre);
        page.MarginRight(1.5f, Unit.Centimetre);
        page.DefaultTextStyle(t => t.FontFamily(FontFamily).FontSize(10.5f).FontColor(Ink).LineHeight(1.25f));
    }

    private static void ContractPage(PageDescriptor page, Contract contract, ContractDocText text, bool draft)
    {
        Setup(page);
        var kk = text.Lang == ContractLang.Kk;

        page.Header().PaddingBottom(6).Row(row =>
        {
            row.RelativeItem().Text(kk ? "Қазақ тіліндегі мәтін" : "Текст на русском языке").FontSize(8).FontColor(Muted);
            row.RelativeItem().AlignRight().Text(draft
                ? (kk ? "ЖОБА — қол қоюға жатпайды" : "ПРОЕКТ — не для подписания")
                : $"№ {contract.Number}").FontSize(8).FontColor(draft ? Colors.Red.Darken1 : Muted);
        });

        page.Content().Column(col =>
        {
            col.Spacing(5);
            col.Item().AlignCenter().Text(text.Title).Bold().FontSize(13);
            col.Item().AlignCenter().PaddingHorizontal(40).Text(t =>
            {
                t.AlignCenter();
                t.Span(text.Subtitle).Bold();
            });
            col.Item().PaddingTop(8).Row(row =>
            {
                row.RelativeItem().Text(text.CityLine);
                row.RelativeItem().AlignRight().Text(text.DateLine);
            });
            col.Item().PaddingTop(6).Text(t =>
            {
                t.Justify();
                t.ParagraphFirstLineIndentation(20);
                t.Span(text.Preamble);
            });

            foreach (var section in text.Sections)
            {
                col.Item().PaddingTop(6).AlignCenter().Text(section.Heading).Bold();
                var number = section.Heading.Split('.')[0];
                for (var i = 0; i < section.Clauses.Count; i++)
                {
                    var clause = section.Clauses[i];
                    col.Item().Text(t =>
                    {
                        t.Justify();
                        t.ParagraphFirstLineIndentation(20);
                        t.Span($"{number}.{i + 1}. ").SemiBold();
                        t.Span(clause);
                    });
                }
            }

            col.Item().PaddingTop(8).AlignCenter().Text(text.RequisitesHeading).Bold();
            col.Item().ShowEntire().Row(row =>
            {
                row.Spacing(18);
                row.RelativeItem().Element(e => Requisites(e, text.Customer));
                row.RelativeItem().Element(e => Requisites(e, text.Executor));
            });
        });

        page.Footer().AlignCenter().Text(t =>
        {
            t.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
            t.Span($"№ {contract.Number} · ");
            t.Span(kk ? "бет " : "стр. ");
            t.CurrentPageNumber();
            t.Span(" / ");
            t.TotalPages();
        });
    }

    private static void Requisites(IContainer container, PartyRequisites p)
    {
        container.BorderTop(1).BorderColor(Line).PaddingTop(6).Column(col =>
        {
            col.Spacing(2);
            col.Item().Text(p.RoleTitle).Bold();
            col.Item().Text(p.Name).SemiBold();
            foreach (var (label, value) in p.Lines)
                col.Item().Text(t =>
                {
                    t.Span(label + ": ").FontColor(Muted);
                    t.Span(value);
                });
            col.Item().PaddingTop(8).Text(p.Position);
            col.Item().PaddingTop(14).Row(r =>
            {
                r.RelativeItem().BorderBottom(0.7f).BorderColor(Ink).Height(12);
                r.ConstantItem(6);
                r.AutoItem().AlignBottom().Text(p.ShortName);
            });
            col.Item().Text(p.SignatureCaption).FontSize(7.5f).FontColor(Muted);
        });
    }

    private static void SignaturesPage(PageDescriptor page, Contract contract, IReadOnlyList<ContractSignature> signatures)
    {
        Setup(page);
        page.Content().Column(col =>
        {
            col.Spacing(6);
            col.Item().AlignCenter().Text("ЭЦҚ ТУРАЛЫ МӘЛІМЕТТЕР / СВЕДЕНИЯ ОБ ЭЦП").Bold().FontSize(12);
            col.Item().AlignCenter().Text($"Шарт / Договор № {contract.Number}" +
                (contract.ContractDate is { } d ? $" · {d:dd.MM.yyyy}" : "")).FontColor(Muted);

            col.Item().PaddingTop(6).Background(Color.FromHex("#F4F3FF")).Padding(8).Column(info =>
            {
                info.Spacing(2);
                info.Item().Text(t =>
                {
                    t.Span("Түпнұсқа / Подлинник: ").FontColor(Muted);
                    t.Span($"файл «{FileName(contract)}», {contract.FileSizeBytes:N0} байт");
                });
                info.Item().Text(t =>
                {
                    t.Span("SHA-256: ").FontColor(Muted);
                    t.Span(contract.FileSha256 ?? "—").FontSize(8.5f);
                });
                info.Item().Text("Бұл парақ ақпарат үшін. Заңдық күші бар — түпнұсқа PDF және CMS (.cms) қолтаңба файлдары. / " +
                                 "Этот лист — для сведения. Юридическую силу имеют исходный PDF и файлы подписей CMS (.cms).")
                    .FontSize(8.5f).FontColor(Muted);
            });

            if (signatures.Count == 0)
                col.Item().PaddingTop(10).Text("Қолтаңбалар жоқ / Подписей нет").Italic().FontColor(Muted);

            foreach (var s in signatures.OrderBy(s => s.SignedAt))
            {
                var party = s.Party == ContractPartyRole.Executor ? "Орындаушы / Исполнитель" : "Тапсырыс беруші / Заказчик";
                col.Item().PaddingTop(8).Border(1).BorderColor(Line).Padding(10).Column(box =>
                {
                    box.Spacing(2);
                    box.Item().Row(r =>
                    {
                        r.RelativeItem().Text(party).Bold();
                        r.AutoItem().Text("ЭЦҚ тексерілді / ЭЦП проверена").FontColor(Color.FromHex("#0F7B5F")).SemiBold();
                    });
                    Field(box, "Қол қойған / Подписал", s.SignerName);
                    Field(box, "ЖСН / ИИН", s.SignerIin);
                    Field(box, "Ұйым / Организация", $"{s.OrganizationName} (БСН / БИН {s.OrganizationBin})");
                    Field(box, "Қол қойылған уақыт / Время подписания",
                        $"{new DateTimeOffset(s.SignedAt, TimeSpan.Zero).ToOffset(Astana):dd.MM.yyyy HH:mm:ss} (UTC+5)");
                    Field(box, "Сертификат №", s.CertificateSerial);
                    Field(box, "Берген / Издатель", s.CertificateIssuer);
                    Field(box, "Жарамды / Действителен", $"{s.CertificateNotBefore:dd.MM.yyyy} — {s.CertificateNotAfter:dd.MM.yyyy}");
                    Field(box, "Алгоритм / Алгоритм", s.KeyAlgorithm);
                });
            }
        });
        page.Footer().AlignCenter().Text(t =>
        {
            t.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
            t.Span($"№ {contract.Number} · бет / стр. ");
            t.CurrentPageNumber();
            t.Span(" / ");
            t.TotalPages();
        });
    }

    private static void Field(ColumnDescriptor col, string label, string? value) =>
        col.Item().Text(t =>
        {
            t.Span(label + ": ").FontColor(Muted).FontSize(9);
            t.Span(value ?? "—").FontSize(9.5f);
        });

    public static string FileName(Contract c) =>
        $"Шарт-Договор-{c.Number.Replace('/', '-')}" + (c.ContractDate is null ? "-проект" : "") + ".pdf";
}
