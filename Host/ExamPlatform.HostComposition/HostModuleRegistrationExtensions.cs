using EnrollmentService.Services;
using ExamPlatform.BuildingBlocks.Abstractions;
using ExamPlatform.BuildingBlocks.Persistence;
using ExamPlatform.HostComposition.Adapters;
using ExamPlatform.HostComposition.Workers;
using Microsoft.Extensions.DependencyInjection;
using WalletService.Services;

namespace ExamPlatform.HostComposition;

public static class HostModuleRegistrationExtensions
{
    /// <summary>
    /// Registers all 13 Modular Monolith modules, cross-module port adapters,
    /// integration event handlers, and token security validators once for both API and Worker hosts.
    /// </summary>
    public static IServiceCollection AddExamPlatformModules(this IServiceCollection services)
    {
        // --- AuthService ---
        services.AddTransient<AuthService.Services.IEmailService, AuthService.Services.EmailService>();
        services.AddTransient<AuthService.Services.IPhoneService, AuthService.Services.PhoneService>();
        services.AddSingleton<AuthService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<AuthService.Services.MongoDbService>());
        services.AddScoped<AuthService.Services.AuthSecurityStampService>();
        services.AddScoped<AuthService.Services.AuthRelationalSyncService>();
        services.AddScoped<ITokenSecurityValidator>(sp => sp.GetRequiredService<AuthService.Services.AuthSecurityStampService>());
        services.AddScoped<AuthService.Services.SecurityPolicyAndAlertsService>();
        services.AddScoped<ISecurityPolicyProvider>(sp => sp.GetRequiredService<AuthService.Services.SecurityPolicyAndAlertsService>());
        services.AddScoped<ISecurityAlertSink>(sp => sp.GetRequiredService<AuthService.Services.SecurityPolicyAndAlertsService>());
        services.AddScoped<AuthService.Services.AuthPermissionAuthorizationService>();
        services.AddScoped<IPermissionAuthorizationService>(sp => sp.GetRequiredService<AuthService.Services.AuthPermissionAuthorizationService>());
        services.AddScoped<AuthService.Services.ReauthenticationService>();
        services.AddScoped<IReauthenticationVerifier>(sp => sp.GetRequiredService<AuthService.Services.ReauthenticationService>());
        services.AddScoped<AuthService.Services.IReferralRewardHandler, AuthReferralRewardAdapter>();
        services.AddScoped<AuthService.Services.AuthenticationService>();
        services.AddScoped<AuthService.Services.UserService>();
        services.AddScoped<AuthService.Services.RoleService>();
        services.AddScoped<AuthService.Services.PermissionService>();
        services.AddScoped<AuthService.Services.AuditService>();
        services.AddScoped<IPlatformAuditLogger>(sp => sp.GetRequiredService<AuthService.Services.AuditService>());
        services.AddHostedService<AuthService.Services.SecurityAndRbacSeeder>();

        // --- ExamService ---
        services.AddSingleton<ExamService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<ExamService.Services.MongoDbService>());
        services.AddScoped<ExamService.Services.IExamAnalyticsProvider, ExamAnalyticsProviderAdapter>();
        services.AddScoped<ExamService.Controllers.V1.IExamQuestionDetailResolver, ExamQuestionDetailResolver>();
        services.AddScoped<ExamService.Services.IExamQuestionAutomation, ExamQuestionAutomationAdapter>();
        services.AddScoped<ExamService.Services.IExamAnswerKeyEvaluationPort, ExamAnswerKeyEvaluationAdapter>();
        services.AddScoped<ExamService.Services.IExamSeriesAccessAndContentPort, ExamSeriesAccessAndContentAdapter>();
        services.AddScoped<ExamPlatform.BuildingBlocks.Abstractions.IStaffScopeAuthorizationPort, StaffScopeAuthorizationAdapter>();
        services.AddScoped<ExamService.Services.ExamManagementService>();
        services.AddScoped<ExamService.Services.ExamSeriesManagementService>();

        // --- ResultService ---
        services.AddSingleton<ResultService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<ResultService.Services.MongoDbService>());
        services.AddScoped<ResultService.Services.IAttemptEvaluationSource, AttemptEvaluationSourceAdapter>();
        services.AddScoped<ResultService.Services.ICertificateAccessResolver, CertificateAccessResolverAdapter>();
        services.AddScoped<ResultService.Services.IResultDisplayLookup, ResultDisplayLookupAdapter>();
        services.AddScoped<ResultService.Services.IStaffResultsOverviewPort, StaffResultsOverviewAdapter>();
        services.AddScoped<ResultService.Services.EvaluationService>();

        // --- ExamAttemptService ---
        services.AddSingleton<ExamAttemptService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<ExamAttemptService.Services.MongoDbService>());
        services.AddScoped<ExamAttemptService.Services.IAttemptExamProvider, AttemptExamProviderAdapter>();
        services.AddScoped<ExamAttemptService.Services.IAttemptSubmittedHandler, AttemptSubmittedHandlerAdapter>();
        services.AddScoped<ExamAttemptService.Services.IAttemptReopenedHandler, AttemptReopenedHandlerAdapter>();
        services.AddScoped<ExamAttemptService.Services.AttemptManagementService>();

        // --- NotificationService ---
        services.AddSingleton<NotificationService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<NotificationService.Services.MongoDbService>());
        services.AddScoped<NotificationService.Services.INotificationRecipientDirectory, NotificationRecipientDirectoryAdapter>();
        services.AddScoped<NotificationService.Services.ISupportRequestScopePort, SupportRequestScopeAdapter>();
        services.AddScoped<NotificationService.Services.NotificationManagementService>();
        services.AddScoped<NotificationService.Services.SupportRequestService>();
        services.AddScoped<NotificationService.Services.EmailService>();

        // --- QuestionBankService ---
        services.AddSingleton<QuestionBankService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<QuestionBankService.Services.MongoDbService>());
        services.AddScoped<QuestionBankService.Services.QuestionService>();

        // --- ProctoringService ---
        services.AddSingleton<ProctoringService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<ProctoringService.Services.MongoDbService>());
        services.AddScoped<ProctoringService.Services.IProctoringAttemptSuspender, ProctoringAttemptSuspenderAdapter>();
        services.AddScoped<ProctoringService.Services.IProctoringAttemptVerifier, ProctoringAttemptVerifierAdapter>();
        services.AddScoped<ProctoringService.Services.IProctoringSnapshotStorage, ProctoringSnapshotStorageAdapter>();
        services.AddScoped<ProctoringService.Services.ProctoringManagementService>();
        services.AddScoped<ProctoringService.Services.AIAnalysisService>();

        // --- VideoClassesService ---
        services.AddSingleton<VideoClassesService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<VideoClassesService.Services.MongoDbService>());
        services.AddScoped<VideoClassesService.Services.LiveClassService>();
        services.AddScoped<VideoClassesService.Services.IVideoCoursePaymentHandler, VideoCoursePaymentAdapter>();
        services.AddScoped<VideoClassesService.Services.ProgressTrackingService>();
        services.AddScoped<VideoClassesService.Services.CommentService>();
        services.AddScoped<VideoClassesService.Services.CourseManagementService>();

        // --- CourseService ---
        services.AddSingleton<CourseService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<CourseService.Services.MongoDbService>());
        services.AddScoped<CourseService.Services.ICoursePracticeQuestionPort, CoursePracticeQuestionAdapter>();
        services.AddScoped<CourseService.Services.CourseManagementService>();

        // --- AnalyticsService ---
        services.AddSingleton<AnalyticsService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<AnalyticsService.Services.MongoDbService>());
        services.AddScoped<AnalyticsService.Services.IAnalyticsSourcePort, AnalyticsSourcePortAdapter>();
        services.AddScoped<AnalyticsService.Services.AnalyticsManagementService>();

        // --- EnrollmentService ---
        services.AddSingleton<EnrollmentService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<EnrollmentService.Services.MongoDbService>());
        services.AddScoped<EnrollmentService.Services.IWalletPaymentPort, WalletPaymentPortAdapter>();
        services.AddScoped<EnrollmentService.Services.ICoursePurchaseCatalog, CoursePurchaseCatalogAdapter>();
        services.AddScoped<EnrollmentService.Services.IExamPurchaseCatalog, ExamPurchaseCatalogAdapter>();
        services.AddScoped<EnrollmentService.Services.EnrollmentManager>();
        services.AddScoped<CourseService.Services.ICourseEnrollmentLookup, CourseEnrollmentLookupAdapter>();

        // --- WalletService ---
        services.AddSingleton<WalletService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<WalletService.Services.MongoDbService>());
        services.AddScoped<WalletService.Services.IWalletReferralService, WalletReferralServiceAdapter>();
        services.AddScoped<WalletService.Services.IWalletUserDirectory, WalletUserDirectoryAdapter>();
        services.AddScoped<WalletService.Services.WalletManager>();

        // --- StorageService ---
        services.AddSingleton<StorageService.Services.MongoDbService>();
        services.AddSingleton<IMongoIndexDefinitionProvider>(sp => sp.GetRequiredService<StorageService.Services.MongoDbService>());
        services.AddSingleton<StorageService.Services.MediaTicketService>();
        services.AddSingleton<StorageService.Services.LocalStorageService>();
        services.AddSingleton<StorageService.Services.GoogleDriveStorageService>();
        services.AddScoped<StorageService.Services.IProfileAvatarSyncPort, ProfileAvatarSyncAdapter>();
        services.AddScoped<StorageService.Services.IStorageService, StorageService.Services.SmartStorageService>();
        services.AddScoped<CourseService.Services.ICourseMediaSigner, PlatformMediaSignerAdapter>();
        services.AddScoped<VideoClassesService.Services.IVideoMediaSigner, PlatformMediaSignerAdapter>();

        // --- PlatformEngagementService ---
        services.AddScoped<PlatformEngagementService.Contracts.IEngagementDirectoryAndCatalogPort, EngagementDirectoryAdapter>();
        services.AddScoped<IRealtimeNotificationDispatcher, RealtimeNotificationDispatcherAdapter>();
        services.AddScoped<PlatformEngagementService.Services.TeacherConnectionService>();
        services.AddScoped<PlatformEngagementService.Services.GamificationService>();
        services.AddScoped<PlatformEngagementService.Services.LeaderboardAndPointsService>();
        services.AddScoped<PlatformEngagementService.Services.StudyTrackingService>();
        services.AddScoped<IStudyActivityRecorderPort>(sp => sp.GetRequiredService<PlatformEngagementService.Services.StudyTrackingService>());
        services.AddScoped<PlatformEngagementService.Services.PresenceAndMonitoringService>();
        services.AddScoped<PlatformEngagementService.Services.ActivityEventRecorderService>();
        services.AddScoped<IActivityEventRecorder>(sp => sp.GetRequiredService<PlatformEngagementService.Services.ActivityEventRecorderService>());

        // --- Domain Integration Event Consumers ---
        services.AddScoped<AnalyticsIntegrationEventHandler>();
        services.AddScoped<IIntegrationEventHandler<EnrollmentActivatedIntegrationEvent>>(sp =>
            sp.GetRequiredService<AnalyticsIntegrationEventHandler>());
        services.AddScoped<IIntegrationEventHandler<WalletDebitedIntegrationEvent>>(sp =>
            sp.GetRequiredService<AnalyticsIntegrationEventHandler>());
        services.AddScoped<IIntegrationEventHandler<ReferralRewardedIntegrationEvent>>(sp =>
            sp.GetRequiredService<AnalyticsIntegrationEventHandler>());

        return services;
    }

    /// <summary>
    /// Registers hosted background workers (OutboxProcessorWorker, AttemptExpirationWorker, BackgroundJobWorker).
    /// Can run in the standalone Worker host or co-hosted inside the API host when configured.
    /// </summary>
    public static IServiceCollection AddExamPlatformBackgroundWorkers(this IServiceCollection services)
    {
        services.AddHostedService<OutboxProcessorWorker>();
        services.AddHostedService<AttemptExpirationWorker>();
        services.AddHostedService<BackgroundJobWorker>();
        services.AddHostedService<PlatformEngagementService.Services.PresenceAndLeaderboardWorker>();
        services.AddHostedService<MonitoringAggregationWorker>();
        return services;
    }
}
