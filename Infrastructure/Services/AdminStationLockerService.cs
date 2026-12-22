namespace Infrastructure.Services;

using System.Collections.Concurrent;
using Application.DTOs.Admin;
using Application.DTOs.Common;
using Application.Interfaces;
using Domain.Entities;
using Domain.Enums;
using Infrastructure.Mqtt;
using Microsoft.EntityFrameworkCore;

public class AdminStationLockerService : IAdminStationLockerService
{
    public static readonly TimeSpan DefaultSelfTestTimeout = TimeSpan.FromSeconds(30);

    private readonly ISmartLockerDbContext _db;
    private readonly IAuditLogService _auditLog;
    private readonly ILockerNotificationService? _notifications;
    private readonly IMqttPublishService? _mqtt;
    private readonly PendingSelfTests _pendingSelfTests;
    private readonly TimeSpan _selfTestTimeout;

    public AdminStationLockerService(
        ISmartLockerDbContext db,
        IAuditLogService auditLog,
        PendingSelfTests pendingSelfTests,
        ILockerNotificationService? notifications = null,
        IMqttPublishService? mqtt = null,
        TimeSpan? selfTestTimeout = null)
    {
        if (selfTestTimeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(selfTestTimeout), "Self-test timeout must be positive.");

        _db = db;
        _auditLog = auditLog;
        _pendingSelfTests = pendingSelfTests;
        _notifications = notifications;
        _mqtt = mqtt;
        _selfTestTimeout = selfTestTimeout ?? DefaultSelfTestTimeout;
    }

    public async Task<ApiResponse<List<StationAdminDetailDto>>> GetStationsAsync(string? search)
    {
        var query = _db.Stations.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(s => s.Name.Contains(search) || s.Address.Contains(search));
        }

        var stations = await query.ToListAsync();
        var stationIds = stations.Select(s => s.Id).ToList();
        var policies = await _db.PricingPolicies.AsNoTracking()
            .Where(p => stationIds.Contains(p.StationId) && p.EffectiveTo == null)
            .ToListAsync();
        var lockers = await _db.Lockers.AsNoTracking()
            .Where(l => stationIds.Contains(l.StationId))
            .ToListAsync();
        var result = new List<StationAdminDetailDto>();

        foreach (var s in stations)
        {
            var dto = MapStationToAdminDto(s,
                policies.Where(p => p.StationId == s.Id).ToList(),
                lockers.Where(l => l.StationId == s.Id).ToList());
            result.Add(dto);
        }

        return ApiResponse<List<StationAdminDetailDto>>.SuccessResponse(result);
    }

    public async Task<ApiResponse<StationAdminDetailDto>> GetStationByIdAsync(Guid id)
    {
        var station = await _db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        if (station == null)
            return ApiResponse<StationAdminDetailDto>.ErrorResponse("Không tìm thấy trạm tủ");

        var dto = await MapStationToAdminDtoAsync(station);
        return ApiResponse<StationAdminDetailDto>.SuccessResponse(dto);
    }

    public async Task<ApiResponse<StationAdminDetailDto>> CreateStationAsync(CreateStationRequest request, Guid adminUserId)
    {
        TimeOnly.TryParse(request.OpensAt, out var opensAt);
        TimeOnly.TryParse(request.ClosesAt, out var closesAt);

        var station = new Station
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            Address = request.Address,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            Status = StationStatus.ACTIVE,
            OpensAt = opensAt,
            ClosesAt = closesAt,
            ContactPhone = request.ContactPhone,
            TotalS = request.TotalS,
            TotalM = request.TotalM,
            TotalL = request.TotalL,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.Stations.Add(station);

        // Auto-provision master IoT board (UC-A02)
        var deviceCode = $"DEV-{station.Id.ToString()[..8].ToUpperInvariant()}";
        var iotDevice = new IoTDevice
        {
            Id = Guid.NewGuid(),
            StationId = station.Id,
            DeviceCode = deviceCode,
            DeviceType = "MASTER_BOARD",
            FirmwareVersion = "1.0.0",
            ConnectivityStatus = "ONLINE",
            WifiRssi = -55,
            UptimeSeconds = 0,
            LastSeenAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _db.IoTDevices.Add(iotDevice);

        // Auto-generate Lockers (S, M, L) mapped to IoT Device and GPIO pins (UC-A02)
        int lockerIndex = 1;
        var lockers = new List<Locker>();

        for (int i = 0; i < request.TotalS; i++)
        {
            lockers.Add(new Locker
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                IoTDeviceId = iotDevice.Id,
                GpioPin = 26,
                LockerCode = $"S-{lockerIndex:D2}",
                Size = LockerSize.S,
                BusinessStatus = LockerBusinessStatus.AVAILABLE,
                HealthStatus = LockerHealthStatus.HEALTHY,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            lockerIndex++;
        }

        for (int i = 0; i < request.TotalM; i++)
        {
            lockers.Add(new Locker
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                IoTDeviceId = iotDevice.Id,
                GpioPin = 25,
                LockerCode = $"M-{lockerIndex:D2}",
                Size = LockerSize.M,
                BusinessStatus = LockerBusinessStatus.AVAILABLE,
                HealthStatus = LockerHealthStatus.HEALTHY,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            lockerIndex++;
        }

        for (int i = 0; i < request.TotalL; i++)
        {
            lockers.Add(new Locker
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                IoTDeviceId = iotDevice.Id,
                GpioPin = 33,
                LockerCode = $"L-{lockerIndex:D2}",
                Size = LockerSize.L,
                BusinessStatus = LockerBusinessStatus.AVAILABLE,
                HealthStatus = LockerHealthStatus.HEALTHY,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            lockerIndex++;
        }

        _db.Lockers.AddRange(lockers);

        // Add Pricing Policies
        var now = DateTime.UtcNow;
        var policies = new List<PricingPolicy>
        {
            new PricingPolicy
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                Size = LockerSize.S,
                PricePerBlock = request.PriceSPerBlock,
                BlockHours = 1,
                OverdueFeePerHour = request.PriceSPerBlock * 1.5m,
                EffectiveFrom = now,
                CreatedBy = adminUserId,
                CreatedAt = now
            },
            new PricingPolicy
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                Size = LockerSize.M,
                PricePerBlock = request.PriceMPerBlock,
                BlockHours = 1,
                OverdueFeePerHour = request.PriceMPerBlock * 1.5m,
                EffectiveFrom = now,
                CreatedBy = adminUserId,
                CreatedAt = now
            },
            new PricingPolicy
            {
                Id = Guid.NewGuid(),
                StationId = station.Id,
                Size = LockerSize.L,
                PricePerBlock = request.PriceLPerBlock,
                BlockHours = 1,
                OverdueFeePerHour = request.PriceLPerBlock * 1.5m,
                EffectiveFrom = now,
                CreatedBy = adminUserId,
                CreatedAt = now
            }
        };

        _db.PricingPolicies.AddRange(policies);

        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(adminUserId, null, "ADMIN", "CREATE_STATION", "Station", station.Id.ToString(), $"Tạo trạm mới {station.Name} kèm {lockers.Count} ô tủ");

        var dto = await MapStationToAdminDtoAsync(station);
        return ApiResponse<StationAdminDetailDto>.SuccessResponse(dto, "Tạo trạm tủ mới thành công");
    }

    public async Task<ApiResponse<StationAdminDetailDto>> UpdateStationAsync(Guid id, UpdateStationRequest request, Guid adminUserId)
    {
        var station = await _db.Stations.FirstOrDefaultAsync(s => s.Id == id);
        if (station == null)
            return ApiResponse<StationAdminDetailDto>.ErrorResponse("Không tìm thấy trạm tủ");

        TimeOnly.TryParse(request.OpensAt, out var opensAt);
        TimeOnly.TryParse(request.ClosesAt, out var closesAt);

        station.Name = request.Name;
        station.Address = request.Address;
        station.Latitude = request.Latitude;
        station.Longitude = request.Longitude;
        station.Status = request.Status;
        station.OpensAt = opensAt;
        station.ClosesAt = closesAt;
        station.ContactPhone = request.ContactPhone;
        station.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(adminUserId, null, "ADMIN", "UPDATE_STATION", "Station", station.Id.ToString(), $"Cập nhật thông tin trạm {station.Name}");

        var dto = await MapStationToAdminDtoAsync(station);
        return ApiResponse<StationAdminDetailDto>.SuccessResponse(dto, "Cập nhật trạm tủ thành công");
    }

    public async Task<ApiResponse<bool>> DeleteStationAsync(Guid id, Guid adminUserId)
    {
        var station = await _db.Stations.FirstOrDefaultAsync(s => s.Id == id);
        if (station == null)
            return ApiResponse<bool>.ErrorResponse("Không tìm thấy trạm tủ");

        station.Status = StationStatus.INACTIVE;
        station.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(adminUserId, null, "ADMIN", "DISABLE_STATION", "Station", station.Id.ToString(), $"Ngưng hoạt động trạm {station.Name}");

        return ApiResponse<bool>.SuccessResponse(true, "Đã ngưng hoạt động trạm tủ");
    }

    /// <summary>
    /// UC-A03 & UC-A04: Cập nhật biểu giá thuê, mức phí phạt quá hạn và tỷ lệ hoàn tiền khi hủy đơn
    /// </summary>
    public async Task<ApiResponse<bool>> UpdatePricingPolicyAsync(Guid stationId, UpdatePricingPolicyRequest request, Guid adminUserId)
    {
        var station = await _db.Stations.FirstOrDefaultAsync(s => s.Id == stationId);
        if (station == null)
            return ApiResponse<bool>.ErrorResponse("Không tìm thấy trạm tủ");

        // Expire existing policy
        var existingPolicy = await _db.PricingPolicies
            .FirstOrDefaultAsync(p => p.StationId == stationId && p.Size == request.Size && p.EffectiveTo == null);

        var now = DateTime.UtcNow;
        if (existingPolicy != null)
        {
            existingPolicy.EffectiveTo = now;
        }

        var earlyRate = Math.Clamp(request.RefundRateEarly, 0m, 1m);
        var lateRate = Math.Clamp(request.RefundRateLate, 0m, 1m);
        var cutoffHours = request.RefundCutoffHours > 0 ? request.RefundCutoffHours : (short)2;
        var noShowMinutes = request.NoShowWindowMinutes > 0 ? request.NoShowWindowMinutes : (short)30;

        var newPolicy = new PricingPolicy
        {
            Id = Guid.NewGuid(),
            StationId = stationId,
            Size = request.Size,
            PricePerBlock = request.PricePerBlock,
            BlockHours = request.BlockHours > 0 ? request.BlockHours : (short)1,
            OverdueFeePerHour = request.OverdueFeePerHour,
            GracePeriodMinutes = request.GracePeriodMinutes >= 0 ? request.GracePeriodMinutes : (short)15,
            RefundCutoffHours = cutoffHours,
            RefundRateEarly = earlyRate,
            RefundRateLate = lateRate,
            NoShowWindowMinutes = noShowMinutes,
            MinHours = request.MinHours > 0 ? request.MinHours : (short)1,
            MaxHours = request.MaxHours >= request.MinHours ? request.MaxHours : (short)72,
            EffectiveFrom = now,
            CreatedBy = adminUserId,
            CreatedAt = now
        };

        _db.PricingPolicies.Add(newPolicy);
        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(
            adminUserId,
            null,
            "ADMIN",
            "UPDATE_PRICING",
            "PricingPolicy",
            newPolicy.Id.ToString(),
            $"Cập nhật chính sách giá & phạt/hoàn hủy cỡ {request.Size} tại trạm {station.Name}: Giá={request.PricePerBlock:N0}đ, Phạt quá hạn={request.OverdueFeePerHour:N0}đ/h (Ân hạn {newPolicy.GracePeriodMinutes}p), Hoàn hủy trước {cutoffHours}h={earlyRate * 100:N0}%, sát giờ={lateRate * 100:N0}%"
        );

        return ApiResponse<bool>.SuccessResponse(true, "Cập nhật biểu giá, phí phạt quá hạn và tỷ lệ hoàn hủy thành công");
    }

    public Task<List<Application.DTOs.Kiosk.KioskSizeReservationDto>> GetStationReservationsAsync(Guid stationId) =>
        StationReservationCounts.ReadAsync(_db, stationId);

    public async Task<ApiResponse<List<LockerGridItemDto>>> GetStationLockersGridAsync(Guid stationId)
    {
        var lockers = await _db.Lockers.AsNoTracking()
            .Where(l => l.StationId == stationId)
            .OrderBy(l => l.LockerCode)
            .ToListAsync();

        var activeStatuses = new[] { BookingStatus.CONFIRMED, BookingStatus.STORED };
        var activeBookings = await _db.Bookings.AsNoTracking()
            .Include(b => b.User)
            .Where(b => b.StationId == stationId && activeStatuses.Contains(b.Status))
            .ToListAsync();

        var now = DateTime.UtcNow;
        var devices = await _db.IoTDevices.AsNoTracking().Where(d => d.StationId == stationId).ToDictionaryAsync(d => d.Id);
        var grid = lockers.Select(l =>
        {
            var booking = activeBookings.FirstOrDefault(b => b.LockerId == l.Id);
            var device = l.IoTDeviceId.HasValue ? devices.GetValueOrDefault(l.IoTDeviceId.Value) : null;
            ActiveBookingBriefDto? bookingBrief = null;
            if (booking != null)
            {
                bookingBrief = new ActiveBookingBriefDto
                {
                    BookingId = booking.Id,
                    BookingCode = booking.BookingCode,
                    CustomerName = booking.User.FullName,
                    CustomerPhone = booking.User.Phone,
                    StartAt = booking.StartAt,
                    EndAt = booking.EndAt,
                    IsOverdue = booking.IsOverdue
                };
            }

            return new LockerGridItemDto
            {
                Id = l.Id,
                StationId = l.StationId,
                LockerCode = l.LockerCode,
                Size = l.Size.ToString(),
                GpioPin = l.GpioPin,
                BusinessStatus = l.BusinessStatus.ToString(),
                HealthStatus = l.HealthStatus.ToString(),
                DoorState = l.DoorState,
                LastDoorEventAt = l.LastDoorEventAt,
                IoTDeviceId = l.IoTDeviceId,
                DeviceCode = device?.DeviceCode,
                FirmwareVersion = device?.FirmwareVersion,
                LastSeenAt = device?.LastSeenAt,
                ConnectivityStatus = device == null ? "UNMAPPED" :
                    device.LastSeenAt == null || device.LastSeenAt < now.AddSeconds(-60) || device.LastSeenAt > now.AddSeconds(10)
                        ? "OFFLINE" : device.ConnectivityStatus,
                Notes = l.Notes,
                CurrentBooking = bookingBrief
            };
        }).ToList();

        return ApiResponse<List<LockerGridItemDto>>.SuccessResponse(grid);
    }

    public Task<ApiResponse<bool>> UpdateLockerStatusAsync(Guid lockerId, UpdateLockerStatusRequest request, Guid adminUserId) =>
        _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (_db.Database.IsRelational() && _db is DbContext tracked) tracked.ChangeTracker.Clear();
            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            var result = await UpdateLockerStatusCoreAsync(lockerId, request, adminUserId);
            if (result.Success && transaction != null) await transaction.CommitAsync();
            if (result.Success && _notifications != null)
            {
                // Delivery cannot roll back the committed operation; polling recovers a dropped event.
                try { var stationId = await _db.Lockers.Where(l => l.Id == lockerId).Select(l => l.StationId).SingleAsync();
                    await _notifications.NotifyLockerStatusChangedAsync(stationId, lockerId);
                    await _notifications.NotifyOpsNotificationsChangedAsync(); } catch { }
            }
            return result;
        });

    private async Task<ApiResponse<bool>> UpdateLockerStatusCoreAsync(Guid lockerId, UpdateLockerStatusRequest request, Guid adminUserId)
    {
        var locker = await _db.Lockers.FirstOrDefaultAsync(l => l.Id == lockerId);
        if (locker == null)
            return ApiResponse<bool>.ErrorResponse("Không tìm thấy ô tủ");

        if (!Enum.IsDefined(request.BusinessStatus) || !Enum.IsDefined(request.HealthStatus))
            return ApiResponse<bool>.ErrorResponse("Trạng thái không hợp lệ");
        if (request.BusinessStatus is LockerBusinessStatus.RESERVED or LockerBusinessStatus.OCCUPIED)
            return ApiResponse<bool>.ErrorResponse("Trạng thái giữ chỗ/lưu đồ chỉ được cập nhật theo luồng đơn hàng");
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length < 5)
            return ApiResponse<bool>.ErrorResponse("Cần lý do tối thiểu 5 ký tự");
        if (await _db.Bookings.AnyAsync(b => b.LockerId == lockerId &&
            (b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED || b.Status == BookingStatus.PENDING_PAYMENT)))
            return ApiResponse<bool>.ErrorResponse("Ô tủ đang có đơn hoạt động; xử lý qua luồng sự cố của đơn");
        if (request.BusinessStatus == LockerBusinessStatus.AVAILABLE)
        {
            if (request.HealthStatus != LockerHealthStatus.HEALTHY)
                return ApiResponse<bool>.ErrorResponse("Chỉ đưa ngăn tủ có tình trạng sức khỏe tốt (HEALTHY) về khả dụng");
            if (locker.DoorState == "OPEN")
                return ApiResponse<bool>.ErrorResponse("Cảm biến báo cửa ngăn đang mở; hãy đóng cửa trước khi đưa về khả dụng");
        }
        var trimmedReason = request.Reason.Trim();
        var oldStatus = locker.BusinessStatus;
        locker.BusinessStatus = request.BusinessStatus;
        locker.HealthStatus = request.HealthStatus;
        locker.Notes = trimmedReason;
        locker.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(adminUserId, null, "ADMIN", "UPDATE_LOCKER_STATUS", "Locker", locker.Id.ToString(), $"Đổi trạng thái tủ {locker.LockerCode} từ {oldStatus} sang {request.BusinessStatus}. Lý do: {trimmedReason}");

        return ApiResponse<bool>.SuccessResponse(true, "Cập nhật trạng thái tủ thành công");
    }

    public async Task<ApiResponse<bool>> CreateMaintenanceTicketAsync(CreateMaintenanceTicketRequest request, Guid reportedByUserId)
    {
        Guid stationId = Guid.Empty;
        if (request.LockerId.HasValue)
        {
            var locker = await _db.Lockers.FirstOrDefaultAsync(l => l.Id == request.LockerId.Value);
            if (locker != null)
            {
                stationId = locker.StationId;
                locker.BusinessStatus = LockerBusinessStatus.MAINTENANCE;
                locker.HealthStatus = LockerHealthStatus.WARNING;
            }
        }

        var ticket = new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            TicketCode = $"MT-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpper()}",
            StationId = stationId,
            LockerId = request.LockerId,
            IoTDeviceId = request.IoTDeviceId,
            ReportedByUserId = reportedByUserId,
            AssignedStaffId = request.AssignedStaffId,
            IssueDescription = request.IssueDescription,
            Status = MaintenanceStatus.OPEN,
            Priority = request.Priority,
            CreatedAt = DateTime.UtcNow
        };

        _db.MaintenanceTickets.Add(ticket);
        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(reportedByUserId, null, "STAFF", "CREATE_MAINTENANCE_TICKET", "MaintenanceTicket", ticket.Id.ToString(), $"Tạo phiếu bảo trì {ticket.TicketCode}: {request.IssueDescription}");

        return ApiResponse<bool>.SuccessResponse(true, "Tạo phiếu bảo trì thành công");
    }

    private async Task<StationAdminDetailDto> MapStationToAdminDtoAsync(Station station)
    {
        var policies = await _db.PricingPolicies.AsNoTracking()
            .Where(p => p.StationId == station.Id && p.EffectiveTo == null)
            .ToListAsync();

        var lockers = await _db.Lockers.AsNoTracking()
            .Where(l => l.StationId == station.Id)
            .ToListAsync();

        return MapStationToAdminDto(station, policies, lockers);
    }

    private static StationAdminDetailDto MapStationToAdminDto(
        Station station, List<PricingPolicy> policies, List<Locker> lockers)
    {
        return new StationAdminDetailDto
        {
            Id = station.Id,
            Name = station.Name,
            Address = station.Address,
            Latitude = station.Latitude,
            Longitude = station.Longitude,
            Status = station.Status.ToString(),
            OpensAt = station.OpensAt.ToString("HH:mm"),
            ClosesAt = station.ClosesAt.ToString("HH:mm"),
            ContactPhone = station.ContactPhone,
            TotalS = station.TotalS,
            TotalM = station.TotalM,
            TotalL = station.TotalL,
            AvailableS = lockers.Count(l => l.Size == LockerSize.S && l.BusinessStatus == LockerBusinessStatus.AVAILABLE),
            AvailableM = lockers.Count(l => l.Size == LockerSize.M && l.BusinessStatus == LockerBusinessStatus.AVAILABLE),
            AvailableL = lockers.Count(l => l.Size == LockerSize.L && l.BusinessStatus == LockerBusinessStatus.AVAILABLE),
            PriceS = policies.FirstOrDefault(p => p.Size == LockerSize.S)?.PricePerBlock,
            PriceM = policies.FirstOrDefault(p => p.Size == LockerSize.M)?.PricePerBlock,
            PriceL = policies.FirstOrDefault(p => p.Size == LockerSize.L)?.PricePerBlock,
            PricingPolicies = policies
                .OrderBy(p => p.Size)
                .Select(p => new StationPricingPolicyDto
                {
                    Id = p.Id,
                    Size = p.Size.ToString(),
                    PricePerBlock = p.PricePerBlock,
                    BlockHours = p.BlockHours,
                    OverdueFeePerHour = p.OverdueFeePerHour,
                    GracePeriodMinutes = p.GracePeriodMinutes,
                    RefundCutoffHours = p.RefundCutoffHours,
                    RefundRateEarly = p.RefundRateEarly,
                    RefundRateLate = p.RefundRateLate,
                    MinHours = p.MinHours,
                    MaxHours = p.MaxHours,
                    NoShowWindowMinutes = p.NoShowWindowMinutes,
                    EffectiveFrom = p.EffectiveFrom
                }).ToList(),
            CreatedAt = station.CreatedAt
        };
    }

    public async Task<ApiResponse<DeviceControlResultDto>> RebootDeviceAsync(Guid stationId, Guid adminUserId)
    {
        var station = await _db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stationId);
        if (station == null)
            return ApiResponse<DeviceControlResultDto>.ErrorResponse("Không tìm thấy thông tin trạm.");

        var device = await _db.IoTDevices.AsNoTracking().FirstOrDefaultAsync(d => d.StationId == stationId);
        if (device == null)
            return ApiResponse<DeviceControlResultDto>.ErrorResponse($"Trạm '{station.Name}' chưa được cấu hình mạch phần cứng IoT (Chưa gắn vi điều khiển ESP32).");

        var deviceCode = device.DeviceCode;

        if (_mqtt == null || !await _mqtt.PublishRebootCommandAsync(deviceCode))
            return ApiResponse<DeviceControlResultDto>.ErrorResponse("Không thể phát lệnh Reboot qua MQTT (broker mất kết nối).");

        // Rebooting is a transient UI event. Connectivity is updated from device telemetry.

        if (_notifications != null)
        {
            await _notifications.NotifyDeviceRebootingAsync(stationId, deviceCode);
        }

        await _auditLog.LogAsync(
            adminUserId,
            null,
            "STAFF",
            "DEVICE_REBOOT",
            "Station",
            stationId.ToString(),
            $"Khởi động lại ESP32 từ xa cho thiết bị '{deviceCode}' tại trạm '{station.Name}'.");

        return ApiResponse<DeviceControlResultDto>.SuccessResponse(new DeviceControlResultDto
        {
            DeviceCode = deviceCode,
            Command = "REBOOT",
            Message = $"Đã phát lệnh khởi động lại ESP32 ({deviceCode}). Thiết bị sẽ kết nối lại sau 3-5 giây.",
            SentAt = DateTime.UtcNow
        });
    }

    public async Task<ApiResponse<DeviceControlResultDto>> TriggerSelfTestAsync(Guid stationId, Guid adminUserId, CancellationToken ct = default)
    {
        var station = await _db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stationId, ct);
        if (station == null)
            return ApiResponse<DeviceControlResultDto>.ErrorResponse("Không tìm thấy thông tin trạm.");

        var device = await _db.IoTDevices.AsNoTracking().FirstOrDefaultAsync(d => d.StationId == stationId, ct);
        if (device == null)
            return ApiResponse<DeviceControlResultDto>.ErrorResponse($"Trạm '{station.Name}' chưa được cấu hình mạch phần cứng IoT (Chưa gắn vi điều khiển ESP32).");

        if (!IsDeviceOnline(device, DateTime.UtcNow))
            return ApiResponse<DeviceControlResultDto>.ErrorResponse("Thiết bị đang offline. Hãy kết nối thiết bị trước khi chạy Self-Test.");

        var deviceCode = device.DeviceCode;
        var requestId = Guid.NewGuid().ToString("N");
        var response = _pendingSelfTests.TryStart(deviceCode, requestId);
        if (response == null)
            return ApiResponse<DeviceControlResultDto>.ErrorResponse("Thiết bị đang chạy Self-Test. Vui lòng đợi kết quả.");

        try
        {
            ct.ThrowIfCancellationRequested();
            var sentAt = DateTime.UtcNow;
            if (_mqtt == null || !await _mqtt.PublishSelfTestCommandAsync(deviceCode, requestId))
                return ApiResponse<DeviceControlResultDto>.ErrorResponse("Không thể phát lệnh Self-Test qua MQTT.");

            await _auditLog.LogAsync(
                adminUserId,
                null,
                "STAFF",
                "DEVICE_SELF_TEST",
                "Station",
                stationId.ToString(),
                $"Kích hoạt Self-Test cho thiết bị '{deviceCode}' tại trạm '{station.Name}'.");

            var diagnostics = await response.WaitAsync(_selfTestTimeout, ct);
            return ApiResponse<DeviceControlResultDto>.SuccessResponse(new DeviceControlResultDto
            {
                DeviceCode = deviceCode,
                Command = "SELF_TEST",
                Message = $"Đã nhận kết quả Self-Test từ thiết bị {deviceCode}.",
                SentAt = sentAt,
                Diagnostics = diagnostics
            });
        }
        catch (TimeoutException)
        {
            return ApiResponse<DeviceControlResultDto>.ErrorResponse(FormatSelfTestTimeoutMessage(_selfTestTimeout));
        }
        finally
        {
            _pendingSelfTests.Remove(deviceCode);
        }
    }

    public static string FormatSelfTestTimeoutMessage(TimeSpan timeout)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        return $"Thiết bị chưa phản hồi Self-Test trong {seconds} giây.";
    }

    private static bool IsDeviceOnline(IoTDevice device, DateTime now) =>
        device.ConnectivityStatus == "ONLINE" && device.LastSeenAt >= now.AddMinutes(-2);

    public async Task<ApiResponse<List<IoTDeviceDto>>> GetIoTDevicesAsync()
    {
        var devices = await _db.IoTDevices.Include(d => d.Station).AsNoTracking().ToListAsync();
        var stations = await _db.Stations.AsNoTracking().ToListAsync();
        var result = new List<IoTDeviceDto>();
        var now = DateTime.UtcNow;

        foreach (var s in stations)
        {
            var dev = devices.FirstOrDefault(d => d.StationId == s.Id);
            if (dev != null)
            {
                // Trạm ĐÃ CẤU HÌNH vi điều khiển phần cứng
                // Kiểm tra trạng thái thực tế: nếu LastSeenAt quá 2 phút trước thì tính là OFFLINE
                var isLive = IsDeviceOnline(dev, now);
                var actualStatus = isLive ? "ONLINE" : "OFFLINE";

                result.Add(new IoTDeviceDto
                {
                    Id = dev.Id,
                    StationId = s.Id,
                    StationName = s.Name,
                    StationAddress = s.Address,
                    DeviceCode = dev.DeviceCode,
                    DeviceType = dev.DeviceType,
                    FirmwareVersion = dev.FirmwareVersion,
                    ConnectivityStatus = actualStatus,
                    WifiRssi = dev.WifiRssi,
                    UptimeSeconds = dev.UptimeSeconds,
                    LastSeenAt = dev.LastSeenAt,
                    CreatedAt = dev.CreatedAt,
                    IsProvisioned = true,
                    LastBssid = dev.LastBssid,
                    LastSsid = dev.LastSsid,
                    LocationName = dev.LocationName,
                    LocationLatitude = dev.LocationLatitude,
                    LocationLongitude = dev.LocationLongitude,
                    LocationUpdatedAt = dev.LocationUpdatedAt,
                    LocationChangedWhileOffline = dev.LocationChangedWhileOffline,
                    LocationSource = dev.LocationSource,
                    LocationAccuracyMeters = dev.LocationAccuracyMeters
                });
            }
            else
            {
                // Trạm CHƯA GẮN vi điều khiển phần cứng (thực tế chưa lắp đặt)
                result.Add(new IoTDeviceDto
                {
                    Id = Guid.Empty,
                    StationId = s.Id,
                    StationName = s.Name,
                    StationAddress = s.Address,
                    DeviceCode = "CHƯA_GẮN",
                    DeviceType = "CHƯA CÓ",
                    FirmwareVersion = "--",
                    ConnectivityStatus = "UNPROVISIONED",
                    WifiRssi = null,
                    UptimeSeconds = null,
                    LastSeenAt = null,
                    CreatedAt = s.CreatedAt,
                    IsProvisioned = false
                });
            }
        }

        return ApiResponse<List<IoTDeviceDto>>.SuccessResponse(result);
    }

    private static readonly ConcurrentDictionary<Guid, StationSecurityThresholdsDto> _stationSecuritySettings = new();

    public async Task<ApiResponse<IReadOnlyList<SpareLockerOptionDto>>> GetSpareLockerOptionsAsync(Guid lockerId)
    {
        var stuckLocker = await SwapSourceLockers().AsNoTracking().FirstOrDefaultAsync(l => l.Id == lockerId);
        if (stuckLocker == null)
            return ApiResponse<IReadOnlyList<SpareLockerOptionDto>>.ErrorResponse("Không tìm thấy thông tin ô tủ yêu cầu.");

        var spares = await FindSpareLockersAsync(stuckLocker, DateTime.UtcNow);
        return ApiResponse<IReadOnlyList<SpareLockerOptionDto>>.SuccessResponse(
            spares.Select(l => new SpareLockerOptionDto(l.Id, l.LockerCode, l.Size.ToString())).ToList());
    }

    public async Task<ApiResponse<SwapSpareLockerResultDto>> SwapSpareLockerAsync(Guid lockerId, SwapSpareLockerRequest request, Guid adminUserId)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length < 5 || reason.Length > 500)
            return ApiResponse<SwapSpareLockerResultDto>.ErrorResponse("Nhập lý do đổi hộc từ 5 đến 500 ký tự.");

        var started = false;
        var (result, stationId, deviceCode) = await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            if (started && _db is DbContext context)
                context.ChangeTracker.Clear();
            started = true;

            await using var transaction = _db.Database.IsRelational()
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;

            var swap = await SwapSpareLockerCoreAsync(lockerId, request, reason, adminUserId);
            if (swap.Result.Success && transaction != null)
                await transaction.CommitAsync();
            return swap;
        });

        if (!result.Success || result.Data is not { } data)
            return result;

        if (request.OpenNewLocker)
        {
            data.UnlockCommandSent = _mqtt != null && deviceCode != null
                && await _mqtt.PublishUnlockCommandAsync(deviceCode, data.NewLockerId, data.NewLockerCode);
        }

        await _auditLog.LogAsync(adminUserId, null, "STAFF", "LOCKER_SWAP_SPARE", "Locker", lockerId.ToString(),
            $"UC-S12: Đổi ô '{data.OldLockerCode}' sang '{data.NewLockerCode}' (cỡ {data.Size}) cho đơn '{data.BookingCode ?? "N/A"}'. Lý do: {reason}");

        if (_notifications != null)
        {
            try
            {
                await _notifications.NotifyLockerStatusChangedAsync(stationId, lockerId);
                await _notifications.NotifyLockerStatusChangedAsync(stationId, data.NewLockerId);
            }
            catch
            {
                // The committed assignment remains valid. The locker grid can reload it from the API.
            }
        }

        return result;
    }

    private IQueryable<Locker> SwapSourceLockers() => _db.Lockers
        .Include(l => l.Station)
        .Include(l => l.Bookings.Where(b => b.Status == BookingStatus.PENDING_PAYMENT
            || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.STORED));

    private async Task<List<Locker>> FindSpareLockersAsync(Locker source, DateTime now)
    {
        var eligibleSizes = Enum.GetValues<LockerSize>().Where(size => size >= source.Size).ToArray();
        var ready = await LockerAvailability.ReadyLockers(_db, source.StationId, now)
            .Where(l => l.Id != source.Id && eligibleSizes.Contains(l.Size))
            .OrderBy(l => l.LockerCode)
            .ToListAsync();

        var booking = source.Bookings.OrderByDescending(b => b.CreatedAt).FirstOrDefault();
        if (booking != null && booking.EndAt > now && ready.Count > 0)
        {
            var start = booking.StartAt > now ? booking.StartAt : now;
            var reservations = await LockerAvailability.UnassignedReservations(_db, source.StationId, start, booking.EndAt, now)
                .GroupBy(b => b.Size)
                .Select(g => new { Size = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Size, g => g.Count);
            ready = ready.GroupBy(l => l.Size)
                .Where(g => g.Count() > reservations.GetValueOrDefault(g.Key))
                .SelectMany(g => g).ToList();
        }

        var sameSize = ready.Where(l => l.Size == source.Size).ToList();
        return sameSize.Count > 0 ? sameSize : ready.OrderBy(l => l.Size).ToList();
    }

    private async Task<(ApiResponse<SwapSpareLockerResultDto> Result, Guid StationId, string? DeviceCode)>
        SwapSpareLockerCoreAsync(Guid lockerId, SwapSpareLockerRequest request, string reason, Guid adminUserId)
    {
        static (ApiResponse<SwapSpareLockerResultDto>, Guid, string?) Error(string message) =>
            (ApiResponse<SwapSpareLockerResultDto>.ErrorResponse(message), Guid.Empty, null);

        var stuckLocker = await SwapSourceLockers().FirstOrDefaultAsync(l => l.Id == lockerId);
        if (stuckLocker == null)
            return Error("Không tìm thấy thông tin ô tủ yêu cầu.");

        var booking = stuckLocker.Bookings.OrderByDescending(b => b.CreatedAt).FirstOrDefault();
        if (booking == null && stuckLocker.BusinessStatus is not LockerBusinessStatus.AVAILABLE)
            return Error("Hộc này không còn đơn hoạt động để đổi. Vui lòng tải lại trạng thái hộc.");
        if (booking?.ManualConfirmPhotoUrl is { Length: > 0 })
            return Error("Đơn đang chờ duyệt ảnh lấy đồ. Hoàn tất xử lý ảnh trước khi đổi hộc.");

        var now = DateTime.UtcNow;
        var spares = await FindSpareLockersAsync(stuckLocker, now);
        if (spares.Count == 0)
            return Error($"Trạm '{stuckLocker.Station.Name}' không còn hộc trống cùng cỡ {stuckLocker.Size} hoặc lớn hơn đủ điều kiện để đổi.");

        var spareLocker = request.SpareLockerId is { } requestedId
            ? spares.Find(l => l.Id == requestedId)
            : spares[0];
        if (spareLocker == null)
            return Error("Danh sách hộc dự phòng đã thay đổi. Vui lòng tải lại và chọn hộc khác.");

        var deviceCode = request.OpenNewLocker
            ? await _db.IoTDevices.AsNoTracking().Where(d => d.Id == spareLocker.IoTDeviceId)
                .Select(d => d.DeviceCode).FirstOrDefaultAsync()
            : null;

        stuckLocker.BusinessStatus = LockerBusinessStatus.MAINTENANCE;
        stuckLocker.HealthStatus = LockerHealthStatus.WARNING;
        stuckLocker.Notes = $"[KẸT CƠ HỌC] {reason}. Đã hoán đổi sang ô {spareLocker.LockerCode} lúc {now:HH:mm dd/MM/yyyy}.";
        stuckLocker.UpdatedAt = now;

        _db.MaintenanceTickets.Add(new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            TicketCode = $"TICK-{now:yyMMdd}-{Guid.NewGuid().ToString()[..4].ToUpperInvariant()}",
            StationId = stuckLocker.StationId,
            LockerId = stuckLocker.Id,
            ReportedByUserId = adminUserId,
            IssueDescription = $"Ô {stuckLocker.LockerCode} bị kẹt cơ học: {reason}. Đổi sang hộc dự phòng {spareLocker.LockerCode}.",
            Status = MaintenanceStatus.OPEN,
            Priority = "HIGH",
            CreatedAt = now
        });

        if (booking != null)
        {
            booking.LockerId = spareLocker.Id;
            booking.KioskSessionHash = null;
            booking.KioskSessionExpiresAt = null;
            if (booking.Status == BookingStatus.STORED)
                booking.CheckedOutAt = null;
            else
                booking.CheckedInAt = null;
            booking.UpdatedAt = now;

            spareLocker.BusinessStatus = booking.Status == BookingStatus.STORED
                ? LockerBusinessStatus.OCCUPIED
                : LockerBusinessStatus.RESERVED;
            spareLocker.UpdatedAt = now;
        }

        await _db.SaveChangesAsync();

        return (ApiResponse<SwapSpareLockerResultDto>.SuccessResponse(new SwapSpareLockerResultDto
        {
            OldLockerId = stuckLocker.Id,
            OldLockerCode = stuckLocker.LockerCode,
            NewLockerId = spareLocker.Id,
            NewLockerCode = spareLocker.LockerCode,
            Size = spareLocker.Size.ToString(),
            BookingId = booking?.Id,
            BookingCode = booking?.BookingCode,
            Message = $"Đã đổi sang hộc {spareLocker.LockerCode} (cỡ {spareLocker.Size}). Hộc cũ đã chuyển sang bảo trì.",
            SwappedAt = now
        }), stuckLocker.StationId, deviceCode);
    }

    public async Task<ApiResponse<StationSecurityThresholdsDto>> GetSecurityThresholdsAsync(Guid stationId)
    {
        var station = await _db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stationId);
        if (station == null)
            return ApiResponse<StationSecurityThresholdsDto>.ErrorResponse("Không tìm thấy thông tin trạm.");

        var setting = _stationSecuritySettings.GetOrAdd(stationId, _ => new StationSecurityThresholdsDto
        {
            StationId = station.Id,
            StationName = station.Name,
            DoorAjarTimeoutSeconds = 60,
            MaxConsecutiveFailures = 5,
            VibrationSensitivityLevel = 2,
            EnableBuzzerAlarm = true,
            AutoCreateSecurityIncident = true,
            UpdatedAt = DateTime.UtcNow
        });

        setting.StationName = station.Name;
        return ApiResponse<StationSecurityThresholdsDto>.SuccessResponse(setting);
    }

    public async Task<ApiResponse<StationSecurityThresholdsDto>> UpdateSecurityThresholdsAsync(Guid stationId, UpdateSecurityThresholdsRequest request, Guid adminUserId)
    {
        var station = await _db.Stations.FirstOrDefaultAsync(s => s.Id == stationId);
        if (station == null)
            return ApiResponse<StationSecurityThresholdsDto>.ErrorResponse("Không tìm thấy thông tin trạm.");

        var updated = new StationSecurityThresholdsDto
        {
            StationId = station.Id,
            StationName = station.Name,
            DoorAjarTimeoutSeconds = Math.Clamp(request.DoorAjarTimeoutSeconds, 15, 600),
            MaxConsecutiveFailures = Math.Clamp(request.MaxConsecutiveFailures, 3, 10),
            VibrationSensitivityLevel = Math.Clamp(request.VibrationSensitivityLevel, 1, 3),
            EnableBuzzerAlarm = request.EnableBuzzerAlarm,
            AutoCreateSecurityIncident = request.AutoCreateSecurityIncident,
            UpdatedAt = DateTime.UtcNow
        };

        _stationSecuritySettings[stationId] = updated;

        await _auditLog.LogAsync(
            adminUserId,
            null,
            "STAFF",
            "UPDATE_SECURITY_THRESHOLDS",
            "Station",
            stationId.ToString(),
            $"UC-A11: Cập nhật cấu hình ngưỡng an ninh trạm '{station.Name}': DoorAjarTimeout={updated.DoorAjarTimeoutSeconds}s, MaxFailures={updated.MaxConsecutiveFailures}, Buzzer={updated.EnableBuzzerAlarm}");

        return ApiResponse<StationSecurityThresholdsDto>.SuccessResponse(updated);
    }

    public async Task<ApiResponse<bool>> UpdateLockerHardwareMappingAsync(Guid lockerId, UpdateLockerHardwareMappingRequest request, Guid adminUserId)
    {
        var locker = await _db.Lockers.Include(l => l.Station).FirstOrDefaultAsync(l => l.Id == lockerId);
        if (locker == null)
            return ApiResponse<bool>.ErrorResponse("Không tìm thấy thông tin ô tủ.");

        locker.GpioPin = request.GpioPin;
        if (request.IoTDeviceId.HasValue)
        {
            locker.IoTDeviceId = request.IoTDeviceId.Value == Guid.Empty ? null : request.IoTDeviceId;
        }
        locker.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        await _auditLog.LogAsync(
            adminUserId,
            null,
            "STAFF",
            "UPDATE_LOCKER_MAPPING",
            "Locker",
            lockerId.ToString(),
            $"UC-A02: Cập nhật ánh xạ phần cứng cho ô '{locker.LockerCode}' tại trạm '{locker.Station.Name}': Chân GPIO={locker.GpioPin?.ToString() ?? "Chưa gán"}, IoTDeviceId={locker.IoTDeviceId?.ToString() ?? "Chưa gán"}");

        return ApiResponse<bool>.SuccessResponse(true, "Cập nhật ánh xạ chân vi điều khiển thành công.");
    }

    public async Task<ApiResponse<List<DoorTelemetryItemDto>>> GetDoorTelemetryAsync(Guid stationId)
    {
        var station = await _db.Stations.AsNoTracking().FirstOrDefaultAsync(s => s.Id == stationId);
        if (station == null)
            return ApiResponse<List<DoorTelemetryItemDto>>.ErrorResponse("Không tìm thấy thông tin trạm.");

        var device = await _db.IoTDevices.AsNoTracking().FirstOrDefaultAsync(d => d.StationId == stationId);
        var deviceCode = device?.DeviceCode ?? "SIM-MQTT-001";

        var lockers = await _db.Lockers.AsNoTracking()
            .Where(l => l.StationId == stationId)
            .OrderBy(l => l.LockerCode)
            .Select(l => new DoorTelemetryItemDto
            {
                LockerId = l.Id,
                LockerCode = l.LockerCode,
                Size = l.Size.ToString(),
                DoorState = l.DoorState,
                LastDoorEventAt = l.LastDoorEventAt,
                GpioPin = l.GpioPin,
                SensorGpioPin = l.Size == LockerSize.S ? (short)27 : l.Size == LockerSize.M ? (short)32 : (short)23,
                HealthStatus = l.HealthStatus.ToString(),
                DeviceCode = deviceCode
            })
            .ToListAsync();

        return ApiResponse<List<DoorTelemetryItemDto>>.SuccessResponse(lockers);
    }
}
