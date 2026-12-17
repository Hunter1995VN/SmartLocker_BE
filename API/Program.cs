using System.Text;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using API.Middleware;
using Application.Interfaces;
using Infrastructure.Data;
using Infrastructure.Services;
using Infrastructure.BackgroundJobs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Text.Json;
using System.Text.Json.Serialization;

using SmartInfrastructure;
using Application.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("kiosk-read", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 240, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("kiosk", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var keyFolder = builder.Configuration["TicketProtection:KeyDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys");
var protection = builder.Services.AddDataProtection().SetApplicationName("SmartLocker.AccessTickets")
    .PersistKeysToFileSystem(new DirectoryInfo(keyFolder));
var certificateThumbprint = builder.Configuration["TicketProtection:CertificateThumbprint"];
if (!string.IsNullOrWhiteSpace(certificateThumbprint)) protection.ProtectKeysWithCertificate(certificateThumbprint);
else if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
else throw new InvalidOperationException("Configure TicketProtection:CertificateThumbprint to encrypt the persisted ticket key ring.");
builder.Services.AddSingleton<IAccessPinProtector, API.Services.AccessPinProtector>();

// === Controllers + JSON enum serialization & UTC ISO-8601 formatting ===
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        options.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
        options.JsonSerializerOptions.Converters.Add(new NullableUtcDateTimeJsonConverter());
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

// === CORS (cho phép Frontend React + AllowCredentials cho Google OAuth) ===
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

// === Swagger với Bearer Token support ===
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "SmartLocker API",
        Version = "v1",
        Description = "SmartLocker Management System - .NET 8 Clean Architecture"
    });
    c.CustomSchemaIds(type => type.FullName?.Replace('+', '.') ?? type.Name);
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Nhập JWT token: Bearer {token}"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

// === Database (hỗ trợ cả DefaultConnection và Default) ===
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? builder.Configuration.GetConnectionString("Default");

builder.Services.AddDbContext<SmartLockerDbContext>(options =>
    options.UseSqlServer(
        connectionString,
        sqlOptions => sqlOptions.EnableRetryOnFailure(3)
    ));
builder.Services.AddScoped<ISmartLockerDbContext>(sp =>
    sp.GetRequiredService<SmartLockerDbContext>());

// === Auth module của Quân (JWT, OTP, Google OAuth, Repositories) ===
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddScoped<AuthService>();

// === JWT Authentication (từ module Auth của Quân) ===
var jwtSettings = builder.Configuration.GetSection("JwtSettings");
var secretKey = string.IsNullOrWhiteSpace(jwtSettings["SecretKey"])
    ? "SmartLocker.Super.Secret.Key.2025.MinLength32Chars"
    : jwtSettings["SecretKey"]!;

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings["Issuer"] ?? "SmartLocker",
            ValidAudience = jwtSettings["Audience"] ?? "SmartLocker.Clients",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
            ClockSkew = TimeSpan.FromSeconds(30)
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/locker"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("ADMIN"));
    options.AddPolicy("StaffOrAdmin", policy => policy.RequireRole("ADMIN", "STAFF"));
});

// === Nhiệm's Services (Booking/Payment) ===
builder.Services.AddScoped<IPricingService, PricingService>();
builder.Services.AddScoped<IPaymentGatewayService, PayOSService>();
builder.Services.AddScoped<IBookingService, BookingService>();
builder.Services.AddScoped<IAdminRefundService, AdminRefundService>();
builder.Services.AddScoped<ICustomerRefundService, CustomerRefundService>();
builder.Services.AddScoped<ILostItemWorkflowService, LostItemWorkflowService>();
builder.Services.AddScoped<IKioskTempOpenService, KioskTempOpenService>();
builder.Services.AddScoped<IDoorLeftOpenService, DoorLeftOpenService>();
builder.Services.AddScoped<IPaymentService, PaymentService>();

// === Background Jobs (Nhiệm) ===
if (builder.Configuration.GetValue("BackgroundJobs:Enabled", true))
{
    builder.Services.AddHostedService<BookingExpirationJob>();
    builder.Services.AddHostedService<NoShowJob>();
    builder.Services.AddHostedService<OverdueCheckJob>();
    builder.Services.AddHostedService<LostItemReturnJob>();
    builder.Services.AddHostedService<DoorLeftOpenJob>();
}

// === SignalR & Realtime Locker Notifications ===
builder.Services.AddSignalR();
builder.Services.AddScoped<ILockerNotificationService, API.Services.LockerNotificationService>();

// ============================================================
var app = builder.Build();

// === Middleware Pipeline ===

// Global exception handler (Nhiệm)
app.UseMiddleware<ExceptionHandlingMiddleware>();

// Swagger (luôn bật để dễ demo đồ án)
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "SmartLocker API v1");
    c.RoutePrefix = "swagger";
});

// Fix Cross-Origin-Opener-Policy để Google OAuth popup hoạt động (Quân)
// và hỗ trợ Private Network Access từ trình duyệt trên cùng máy trạm Kiosk
app.Use(async (context, next) =>
{
    context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin-allow-popups";
    context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    await next();
});

app.UseCors("AllowFrontend");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();
app.MapHub<API.Hubs.LockerHub>("/hubs/locker");

// Health check endpoint
// "mqtt" shows whether the broker subscription is up (no credentials or payloads), so a wrong host
// setting, a blocked port or rejected credentials can be told apart without host logs.
app.MapGet("/api/health", (Infrastructure.Mqtt.MqttConnectionStatus mqtt,
        Microsoft.Extensions.Options.IOptions<Infrastructure.Mqtt.MqttOptions> mqttOptions) =>
    Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow, mqtt = mqtt.Snapshot(mqttOptions.Value) }));

// Redirect root to Swagger
app.MapGet("/", () => Results.Redirect("/swagger/index.html"));

app.Run();

/// <summary>
/// Đảm bảo mọi DateTime trả về từ API đều có hậu tố 'Z' chuẩn ISO-8601 UTC.
/// Tránh lỗi lệch 7 tiếng múi giờ khi trình duyệt / thiết bị di động parse raw string.
/// </summary>
public class UtcDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return DateTime.SpecifyKind(reader.GetDateTime(), DateTimeKind.Utc);
    }

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        writer.WriteStringValue(utc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
    }
}

public class NullableUtcDateTimeJsonConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        return DateTime.SpecifyKind(reader.GetDateTime(), DateTimeKind.Utc);
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (!value.HasValue)
        {
            writer.WriteNullValue();
            return;
        }
        var utc = value.Value.Kind == DateTimeKind.Utc ? value.Value : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
        writer.WriteStringValue(utc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
    }
}
