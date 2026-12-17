using Expertise.Infrastructure.Audit;
using Expertise.Infrastructure.Cases;
using Expertise.Infrastructure.Files;
using Expertise.Infrastructure.Portal;
using Expertise.Infrastructure.Signing;
using Microsoft.AspNetCore.DataProtection;
using Expertise.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Expertise.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services,
        IConfiguration config, string contentRootPath)
    {
        services.AddDbContext<AppDbContext>(o =>
            o.UseNpgsql(config.GetConnectionString("Default")
                        ?? throw new InvalidOperationException("Не задана строка подключения ConnectionStrings:Default.")));

        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IAuditService, AuditService>();
        services.AddScoped<ConflictOfInterestChecker>();

        // Ключи Data Protection шифруют закрытые ключи подписи; храним их рядом с данными стенда.
        services.AddDataProtection()
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(contentRootPath, "App_Data", "dp-keys")))
            .SetApplicationName("Expertise");
        services.AddScoped<SignatureService>();

        services.Configure<FileStorageOptions>(config.GetSection("FileStorage"));
        services.AddSingleton<IFileStorage>(sp =>
        {
            var root = sp.GetRequiredService<IOptions<FileStorageOptions>>().Value.RootPath;
            return new LocalFileStorage(Path.IsPathRooted(root) ? root : Path.Combine(contentRootPath, root));
        });
        services.AddSingleton<IAntivirusScanner, EicarStubScanner>();
        services.AddScoped<FileValidator>();

        // Обмен с Порталом: шлюз + очередь (Outbox) + фоновый обработчик.
        services.Configure<PortalOptions>(config.GetSection("Portal"));
        services.AddHttpClient<IPortalGateway, HttpPortalGateway>((sp, c) =>
        {
            c.BaseAddress = new Uri(sp.GetRequiredService<IOptions<PortalOptions>>().Value.BaseUrl);
            c.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddScoped<PortalOutboxProcessor>();
        services.AddScoped<Expertise.Infrastructure.Reports.ReportService>();
        services.AddScoped<Expertise.Infrastructure.Notifications.Notifier>();
        services.AddScoped<Expertise.Infrastructure.Admin.OrganizationAdminService>();
        services.AddScoped<Expertise.Infrastructure.Notifications.DeadlineReminderService>();
        services.AddHostedService<Expertise.Infrastructure.Notifications.DeadlineReminderWorker>();
        services.AddHostedService<PortalOutboxWorker>();

        // Вход и регистрация по ЭЦП (NCALayer).
        services.AddMemoryCache();
        services.Configure<Eds.EdsOptions>(config.GetSection("Eds"));
        services.AddSingleton(sp => new Eds.EdsTestCa(Path.Combine(contentRootPath, "App_Data", "eds-test"),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new Eds.EdsTrustStore(sp.GetRequiredService<IOptions<Eds.EdsOptions>>(),
            sp.GetRequiredService<Eds.EdsTestCa>(), contentRootPath));
        services.AddSingleton<Eds.EdsChallengeService>();
        services.AddHttpClient("ncanode", (sp, c) =>
        {
            var url = sp.GetRequiredService<IOptions<Eds.EdsOptions>>().Value.NcaNodeUrl;
            if (!string.IsNullOrWhiteSpace(url))
                c.BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/");
            c.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddScoped<Eds.EdsVerifier>();
        services.AddScoped<Eds.EdsDocumentVerifier>();
        services.AddScoped<Contracts.ContractService>();
        // Шрифт для PDF договора: своя папка (TTF с казахскими буквами) или системный Times New Roman / PT Serif.
        var fonts = config["Contracts:FontsPath"] ?? "App_Data/fonts";
        Contracts.ContractPdf.Configure(Path.IsPathRooted(fonts) ? fonts : Path.Combine(contentRootPath, fonts));
        services.AddScoped<Eds.EdsAccountService>();
        services.AddScoped<Chat.ChatService>();

        return services;
    }
}
