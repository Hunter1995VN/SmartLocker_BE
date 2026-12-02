namespace Infrastructure.Data.Configurations;

using Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public class IoTDeviceConfiguration : IEntityTypeConfiguration<IoTDevice>
{
    public void Configure(EntityTypeBuilder<IoTDevice> builder)
    {
        builder.ToTable("IoTDevices", tb => tb.HasTrigger("trg_IoTDevices_UpdatedAt"));

        builder.HasKey(x => x.Id);

        builder.Property(x => x.DeviceCode).IsRequired().HasMaxLength(100);
        builder.Property(x => x.DeviceSecretHash).HasMaxLength(255);
        builder.Property(x => x.DeviceType).HasMaxLength(10);
        builder.Property(x => x.MqttClientId).HasMaxLength(100);
        builder.Property(x => x.FirmwareVersion).HasMaxLength(50);
        builder.Property(x => x.ConnectivityStatus).HasMaxLength(10).HasDefaultValue("ONLINE");
        builder.Property(x => x.LastBssid).HasMaxLength(17);
        builder.Property(x => x.LastSsid).HasMaxLength(64);
        builder.Property(x => x.LocationName).HasMaxLength(200);
        builder.Property(x => x.LocationLatitude).HasPrecision(9, 6);
        builder.Property(x => x.LocationLongitude).HasPrecision(9, 6);
        builder.Property(x => x.LocationSource).HasMaxLength(10);

        builder.HasOne(x => x.Station)
            .WithMany()
            .HasForeignKey(x => x.StationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
