using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.StaticWebAssets;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using CharleyCompany.Dashboard.Web.Components;
using CharleyCompany.Dashboard.Web.Components.Account;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Endpoints;
using CharleyCompany.Dashboard.Web.Options;
using CharleyCompany.Dashboard.Web.Services;
using Serilog;
using System.Threading.RateLimiting;
using Wright.Messaging.Client;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

var builder = WebApplication.CreateBuilder(args);
StaticWebAssetsLoader.UseStaticWebAssets(builder.Environment, builder.Configuration);

var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    dataProtectionKeysPath = builder.Environment.IsProduction()
        ? "/var/lib/charlie-company/dataprotection"
        : Path.Combine(builder.Environment.ContentRootPath, "DataProtectionKeys");
}

var logFilePath = builder.Configuration["Logging:FilePath"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "Logs", "charley-dashboard-.log");

try
{
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .MinimumLevel.Information()
        .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
        .WriteTo.Console()
        .WriteTo.File(logFilePath, rollingInterval: RollingInterval.Hour, retainedFileCountLimit: 168, shared: true));

    // Add services to the container.
    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    builder.Services.AddCascadingAuthenticationState();
    builder.Services.AddAuthorization(options =>
        options.AddPolicy(ApplicationRoles.FinanceDashboardPolicy, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => !context.User.IsInRole(ApplicationRoles.OperationsManager))));
    builder.Services.AddScoped<IdentityRedirectManager>();
    builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath))
        .SetApplicationName("CharlieCompanyDashboard");

    builder.Services.AddAuthentication(options =>
        {
            options.DefaultScheme = IdentityConstants.ApplicationScheme;
            options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
        })
        .AddIdentityCookies();

    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
    builder.Services.AddDbContextFactory<ApplicationDbContext>(options =>
        options.UseNpgsql(connectionString));
    builder.Services.AddDatabaseDeveloperPageExceptionFilter();
    builder.Services.AddSingleton<DocumentObjectStore>();
    builder.Services.AddSingleton<RecordFileStore>();
    builder.Services.AddScoped<RecordFileLibrary>();
    builder.Services.AddSingleton<ProposalArchive>();
    builder.Services.AddHostedService(sp=>sp.GetRequiredService<ProposalArchive>());
    builder.Services.AddScoped<ProposalService>();
    builder.Services.AddScoped<CentComJobs>();
    builder.Services.AddScoped<ChangeOrders>();
    builder.Services.AddScoped<WorkforceService>();
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddScoped<JobTimeService>();
    builder.Services.AddScoped<JobBillingService>();
    builder.Services.AddScoped<CustomerMessageService>();
    builder.Services.AddScoped<EngagementService>();
    builder.Services.AddScoped<OperationsLedgerService>();
    builder.Services.AddScoped<WorkerVault>();
    builder.Services.AddHttpClient("CentComProposals",client=>{
        client.BaseAddress=new Uri("https://api.resend.com/");
        client.Timeout=TimeSpan.FromSeconds(30);
    }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false});
    builder.Services.AddHostedService<RecordFileImporter>();
    builder.Services.AddHttpClient<DocumentWorkingDrive>(client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHostedService<DocumentConversionWorker>();

    builder.Services.AddIdentityCore<ApplicationUser>(options =>
        {
            options.SignIn.RequireConfirmedAccount = true;
            options.Stores.SchemaVersion = IdentitySchemaVersions.Version3;
        })
        .AddRoles<IdentityRole>()
        .AddEntityFrameworkStores<ApplicationDbContext>()
        .AddSignInManager()
        .AddDefaultTokenProviders();

    builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));
    builder.Services.AddHttpClient<ResendEmailClient>(client =>
    {
        client.BaseAddress = new Uri("https://api.resend.com/");
        client.Timeout = TimeSpan.FromSeconds(30);
    });
    builder.Services.AddScoped<IEmailSender<ApplicationUser>, SmtpIdentityEmailSender>();
    builder.Services.Configure<HousecallProOptions>(builder.Configuration.GetSection(HousecallProOptions.SectionName));
    builder.Services.Configure<SupplierInvoiceOptions>(builder.Configuration.GetSection(SupplierInvoiceOptions.SectionName));
    builder.Services.AddScoped<SupplierInvoiceService>();
    builder.Services.Configure<HomeDepotHistoryOptions>(builder.Configuration.GetSection(HomeDepotHistoryOptions.SectionName));
    builder.Services.AddScoped<HomeDepotHistoryStore>();
    builder.Services.AddScoped<HomeDepotHistoryService>();
    builder.Services.AddScoped<JobMaterialsService>();
    builder.Services.AddScoped<HomeDepotJobGroupsService>();
    builder.Services.AddScoped<HomeDepotSupplyIntakeService>();
    builder.Services.AddScoped<SupplierReconciliationService>();
    builder.Services.AddScoped<SupplyLibraryExceptionService>();
    builder.Services.AddScoped<VendorPackagingService>();
    builder.Services.AddScoped<SupplierInvoiceRouting>();
    builder.Services.AddRateLimiter(options => options.AddPolicy("supplier-invoices", context => RateLimitPartition.GetTokenBucketLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new TokenBucketRateLimiterOptions
        { TokenLimit = 60, TokensPerPeriod = 60, ReplenishmentPeriod = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 0 })));
    builder.Services.Configure<CentComOptions>(builder.Configuration.GetSection(CentComOptions.SectionName));
    builder.Services.Configure<SerpApiOptions>(builder.Configuration.GetSection(SerpApiOptions.SectionName));
    builder.Services.AddHttpClient<HomeDepotCatalogLookupService>((services, client) =>
    {
        var serpApi = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SerpApiOptions>>().Value;
        client.BaseAddress = new Uri(serpApi.BaseUrl.TrimEnd('/'));
        client.Timeout = TimeSpan.FromSeconds(30);
    });
    builder.Services.Configure<NotificationOptions>(builder.Configuration.GetSection(NotificationOptions.SectionName));
    builder.Services.Configure<ScheduledReportOptions>(builder.Configuration.GetSection(ScheduledReportOptions.SectionName));
    var messagingBaseUrl = builder.Configuration["Messaging:BaseUrl"];
    var messagingApplicationId = builder.Configuration["Messaging:ApplicationId"];
    var messagingApplicationKey = builder.Configuration["Messaging:ApplicationKey"];
    if (Uri.TryCreate(messagingBaseUrl, UriKind.Absolute, out var messagingUri) &&
        !string.IsNullOrWhiteSpace(messagingApplicationId) &&
        !string.IsNullOrWhiteSpace(messagingApplicationKey))
    {
        builder.Services.AddWrightMessagingClient(options =>
        {
            options.BaseAddress = messagingUri;
            options.ApplicationId = messagingApplicationId;
            options.ApplicationKey = messagingApplicationKey;
        });
        builder.Services.AddTransient<ICharlieTextMessagingService, WrightCharlieTextMessagingService>();
    }
    else
    {
        builder.Services.AddSingleton<ICharlieTextMessagingService, UnconfiguredCharlieTextMessagingService>();
    }
    builder.Services.AddSingleton<DashboardNotificationService>();
    builder.Services.AddMemoryCache();
    builder.Services.AddScoped<OperationAccessService>();
    builder.Services.AddScoped<MissionBridge>();
    builder.Services.AddHostedService<MissionDelivery>();
    builder.Services.AddScoped<RecoveryQueue>();
    builder.Services.AddSingleton<DashboardPhotoSource>();
    builder.Services.AddHostedService<RecoveryWorker>();
    builder.Services.AddHttpClient("MissionViewer",client=>client.Timeout=TimeSpan.FromSeconds(45))
        .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler {AllowAutoRedirect=false,UseCookies=false});
    builder.Services.AddScoped<OperationsReportingService>();
    builder.Services.Configure<CompanyCamOptions>(builder.Configuration.GetSection("CompanyCam:Nashville"));
    builder.Services.AddScoped<CompanyCamConnectionService>();
    builder.Services.AddHttpClient("CompanyCam", client =>
    {
        client.BaseAddress = new Uri("https://app.companycam.com/public_api/v1/");
        client.Timeout = TimeSpan.FromSeconds(12);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        .RemoveAllLoggers()
        .AddTypedClient<CompanyCamFridayEvidenceService>();
    builder.Services.Configure<EstimateMediaPilotOptions>(builder.Configuration.GetSection("EstimateMediaPilot"));
    builder.Services.AddSingleton<EstimateMediaProvider>();
    builder.Services.AddSingleton<EstimateMediaStorage>();
    builder.Services.AddHostedService<ProjectPhotoArchive>();
    builder.Services.AddScoped<EstimateMediaWorkspaceService>();
    builder.Services.AddSingleton<EstimateMediaPilot>();
    builder.Services.AddHostedService(sp=>sp.GetRequiredService<EstimateMediaPilot>());
    builder.Services.AddScoped<OperationCatalogService>();
    builder.Services.AddSingleton<OperationalEventBroker>();
    builder.Services.AddScoped<OperationalEventPublisher>();
    builder.Services.AddHostedService<OperationalEventRetentionService>();
    builder.Services.AddHttpClient<RemoteOperationalEventForwarder>();
    builder.Services.AddHostedService(services => services.GetRequiredService<RemoteOperationalEventForwarder>());
    builder.Services.AddRateLimiter(options => options.AddPolicy("observability-ingestion", context => RateLimitPartition.GetTokenBucketLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new TokenBucketRateLimiterOptions { TokenLimit = 120, TokensPerPeriod = 120, ReplenishmentPeriod = TimeSpan.FromMinutes(1), AutoReplenishment = true, QueueLimit = 20 })));
    builder.Services.AddScoped<IFinanceDataSource, DatabaseFinanceDataSource>();
    builder.Services.AddScoped<EmailNotificationSender>();
    builder.Services.AddScoped<IOutboundNotificationSender>(services => services.GetRequiredService<EmailNotificationSender>());
    builder.Services.AddScoped<IOutboundNotificationSender, MobileNotificationSender>();
    builder.Services.AddScoped<WebhookNotificationDispatcher>();
    builder.Services.AddScoped<HousecallProDashboardDataSource>();
    builder.Services.AddScoped<HousecallProConnectionResolver>();
    builder.Services.AddHttpClient("HcpCcvg", client => client.Timeout = TimeSpan.FromSeconds(30))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddScoped<CcvgConnectionService>();
    builder.Services.Configure<CcvgWebhookTestOptions>(builder.Configuration.GetSection("CcvgWebhookTest"));
    builder.Services.AddSingleton<CcvgWebhookTestStore>();
    builder.Services.AddHostedService<CcvgWebhookRetentionWorker>();
    builder.Services.AddRateLimiter(options => options.AddPolicy("ccvg-webhook-test", context =>
        RateLimitPartition.GetFixedWindowLimiter("ccvg-test", partitionKey => new FixedWindowRateLimiterOptions
        { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true })));
    builder.Services.AddHttpClient<HousecallProDataService>();
    builder.Services.AddHttpClient<DeckPreviewGateway>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(45);
        client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        .RemoveAllLoggers();
    builder.Services.AddScoped<DeckPreviewService>();
    builder.Services.AddSingleton<HousecallProCloseRateCache>();
    builder.Services.AddHostedService<HousecallProCloseRateWorker>();
    builder.Services.AddHttpClient<HousecallProInvoiceLookupService>()
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHttpClient<CentComChatClient>((services, client) =>
    {
        var settings = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CentComOptions>>().Value;
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.RequestTimeoutSeconds, 1, 3600));
    });
    builder.Services.AddScoped<CentComTaskAnalysisService>();
    builder.Services.AddScoped<EstimateMaterialEmailService>();
    builder.Services.AddScoped<EstimateOptionsService>();
    builder.Services.AddScoped<EstimateAdminAuditEmailService>();
    builder.Services.AddHostedService<CentComTaskAnalysisWorker>();
    builder.Services.AddScoped<IDashboardDataSource>(services => services.GetRequiredService<HousecallProDashboardDataSource>());
    builder.Services.AddHostedService<HousecallProSyncService>();
    builder.Services.AddScoped<ScheduledReportService>();
    builder.Services.AddHostedService<ScheduledReportWorker>();

    var app = builder.Build();

    // Trusted local maintenance only; this command never starts an HTTP listener or posts AP.
    if (args.Contains("--import-home-depot-csv"))
    {
        var index = Array.IndexOf(args, "--import-home-depot-csv");
        if (index + 1 >= args.Length) throw new ArgumentException("A private CSV path is required.");
        using var intakeScope = app.Services.CreateScope();
        await HomeDepotMaintenance.ImportAsync(intakeScope.ServiceProvider, args[index + 1]);
        return;
    }

    if (args.Contains("--post-pending-nashville-reporting"))
    {
        using var postingScope = app.Services.CreateScope();
        var result = await postingScope.ServiceProvider.GetRequiredService<SupplierInvoiceService>()
            .PostPendingNashvilleReportingAsync(CancellationToken.None);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
        return;
    }

    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        dbContext.Database.Migrate();
        await IdentityBootstrapService.InitializeAsync(scope.ServiceProvider, builder.Configuration);
    }

    // Configure the HTTP request pipeline.
    if (app.Environment.IsDevelopment())
    {
        app.UseMigrationsEndPoint();
    }
    else
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
        app.UseHsts();
    }
    app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
    if (System.Net.IPAddress.TryParse(app.Configuration["Mission:TrustedProxy"],out var proxy))
    {
        var forwarded=new ForwardedHeadersOptions { ForwardedHeaders=Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto };
        forwarded.KnownProxies.Add(proxy);
        app.UseWhen(ctx=>ctx.Request.Path.StartsWithSegments("/api/v1/mission"),
            pipeline=>pipeline.UseForwardedHeaders(forwarded));
    }
    app.UseHttpsRedirection();
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/reports/runs") || context.Request.Path.StartsWithSegments("/workforce"))
        {
            context.Response.Headers.CacheControl = "no-store, private";
            context.Response.Headers.Pragma = "no-cache";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        }
        await next();
    });
    app.UseStaticFiles();

    app.UseSerilogRequestLogging();
    app.UseAntiforgery();
    app.UseRateLimiter();

    app.MapStaticAssets();
    app.MapHealthEndpoints();
    app.MapMissionEndpoints();
    app.MapHousecallProWebhookEndpoints();
    app.MapCcvgWebhookTestEndpoints();
    app.MapObservabilityEndpoints();
    app.MapSupplierInvoiceEndpoints();
    app.MapHomeDepotHistoryEndpoints();
    app.MapDeckPreviewEndpoints();
    app.MapEstimateMediaEndpoints();
    app.MapDocumentControlEndpoints();
    app.MapRecordFiles();
    app.MapWorkforce();
    app.MapProposals();
    app.MapGet("/operations-ledger/{op:int}/{start}/{end}.csv",async (int op,DateOnly start,DateOnly end,
        HttpContext context,OperationsLedgerService service)=>{
        context.Response.Headers.CacheControl="private, no-store";
        try
        {
            var statement=await service.Read(context.User,op,start,end);
            return Results.File(System.Text.Encoding.UTF8.GetBytes(statement.Csv()),"text/csv",$"CentCom-{op}-{start:yyyyMMdd}-{end:yyyyMMdd}.csv");
        }
        catch(UnauthorizedAccessException){return Results.NotFound();}
        catch(WorkforceError){return Results.BadRequest();}
    }).RequireAuthorization(p=>p.RequireRole(ApplicationRoles.Administrator));
    app.MapGet("/billing-files/{id:long}",async (long id,HttpContext context,JobBillingService billing,CancellationToken ct)=>{
        context.Response.Headers.CacheControl="private, no-store";
        try
        {
            var stream=await billing.Download(context.User,id,ct);
            return Results.File(stream,"application/pdf",$"CC-INV-{id}.pdf");
        }
        catch(UnauthorizedAccessException){return Results.NotFound();}
    }).RequireAuthorization(policy=>policy.RequireRole(ApplicationRoles.Administrator));
    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();

    // Add additional endpoints required by the Identity /Account Razor components.
    app.MapAdditionalIdentityEndpoints();

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Charley Company Dashboard terminated unexpectedly.");
    Console.Error.WriteLine(ex);
}
finally
{
    Log.CloseAndFlush();
}
