namespace Infrastructure.Data.Configurations;

using Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

public class WifiAccessPointConfiguration : IEntityTypeConfiguration<WifiAccessPoint>
{
    public void Configure(EntityTypeBuilder<WifiAccessPoint> builder)
    {
        builder.ToTable("WifiAccessPoints");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Bssid).IsRequired().HasMaxLength(17);
        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Latitude).HasPrecision(9, 6);
        builder.Property(x => x.Longitude).HasPrecision(9, 6);
        builder.HasIndex(x => x.Bssid).IsUnique();
    }
}
