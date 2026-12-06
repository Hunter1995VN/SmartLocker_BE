using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Domain.Interfaces;
using Application.Interfaces;
using Infrastructure.Persistence;
using Infrastructure.Persistence.Repositories;
using Infrastructure.Services;

namespace SmartInfrastructure;

/// <summary>
/// Extension method đăng ký các service Infrastructure vào DI container.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<Infrastructure.Mqtt.MqttOptions>(config.GetSection("Mqtt"));
        services.Configure<GeolocationOptions>(config.GetSection("Geolocation"));
        services.AddHttpClient<IWifiGeolocationService, WifiGeolocationService>(c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton<Infrastructure.Mqtt.MqttConnectionStatus>();
        services.AddSingleton<Infrastructure.Mqtt.PendingSelfTests>();
        services.AddSingleton<IMqttPublishService, Infrastructure.Mqtt.MqttPublishService>();
        services.AddScoped<IKioskService, KioskService>();
        services.AddScoped<Infrastructure.Mqtt.DoorEventHandler>();
        services.AddScoped<Infrastructure.Mqtt.HeartbeatEventHandler>();
        services.AddScoped<Infrastructure.Mqtt.DiagnosticsEventHandler>();
        services.AddHostedService<Infrastructure.Mqtt.MqttSubscriberService>();

        // 1. Kết nối SQL Server — hỗ trợ cả DefaultConnection (Nhiệm) và Default (Quân)
        var connStr = config.GetConnectionString("DefaultConnection") 
            ?? config.GetConnectionString("Default")
            ?? "Server=localhost;Database=db65218;Trusted_Connection=True;TrustServerCertificate=True;";

        services.AddDbContext<SmartLockerDbContext>(opts =>
            opts.UseSqlServer(connStr));

        // 2. Bind options
        services.Configure<SmtpSettings>(config.GetSection("SmtpSettings"));
        services.Configure<JwtSettings>(config.GetSection("JwtSettings"));

        // 3. Đăng ký các service Auth (Quân) & Profile
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IOtpRepository, OtpRepository>();
        services.AddSingleton<IOtpGenerator, OtpGenerator>();
        services.AddSingleton<IPasswordHasher, BcryptPasswordHasher>();
        services.AddScoped<IOtpSender, EmailOtpSender>();
        services.AddScoped<Application.Interfaces.IPickupDelegationNotifier, EmailPickupDelegationNotifier>();
        services.AddScoped<Application.Interfaces.ILostItemEmailNotifier, EmailLostItemNotifier>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddHttpClient<IGoogleAuthService, GoogleAuthService>();
        services.AddScoped<IUserAlertService, UserAlertService>();
        services.AddScoped<IUserProfileService, UserProfileService>();

        // 4. Đăng ký các service Admin (Phân hệ Quản trị Vận hành, Khuyến mại & Đối soát)
        services.AddScoped<IAuditLogService, AuditLogService>();
        services.AddScoped<IAdminDashboardService, AdminDashboardService>();
        services.AddScoped<IAdminStationLockerService, AdminStationLockerService>();
        services.AddScoped<IAdminUserService, AdminUserService>();
        services.AddScoped<IAdminBookingService, AdminBookingService>();
        services.AddScoped<IAdminIncidentService, AdminIncidentService>();
        services.AddScoped<IAdminAbandonedPropertyService, AdminAbandonedPropertyService>();
        services.AddScoped<IAdminReconciliationService, AdminReconciliationService>();
        services.AddScoped<IManualRefundService, ManualRefundService>();
        services.AddScoped<IPromotionVoucherService, PromotionVoucherService>();
        services.AddScoped<IFinancialReportService, FinancialReportService>();
        services.AddScoped<IOccupancyAnalyticsService, OccupancyAnalyticsService>();
        services.AddScoped<IOfflineTicketService, OfflineTicketService>();
        services.AddHttpClient<IChatSupportService, GeminiChatSupportService>();

        return services;
    }
}
