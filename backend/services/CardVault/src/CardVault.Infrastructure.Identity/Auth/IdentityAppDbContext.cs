using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CardVault.Infrastructure.Identity.Auth;

public sealed class IdentityAppDbContext : IdentityDbContext<AppUser>
{
    public IdentityAppDbContext(DbContextOptions<IdentityAppDbContext> options) : base(options) { }

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<RefreshToken>(b =>
        {
            b.ToTable("RefreshTokens");
            b.HasKey(x => x.Id);
            b.Property(x => x.UserId).IsRequired();
            b.Property(x => x.TokenHash).IsRequired();
            // Rotation and revocation both set RevokedOn; only one of two concurrent writers may win.
            b.Property(x => x.RevokedOn).IsConcurrencyToken();
            b.HasIndex(x => new { x.UserId, x.TokenHash }).IsUnique();
            // G1-T4: family-wide revocation on refresh-token reuse queries by FamilyId.
            b.HasIndex(x => x.FamilyId);
        });

        builder.Entity<PasswordResetToken>(b =>
        {
            b.ToTable("PasswordResetTokens");
            b.HasKey(x => x.Id);
            b.Property(x => x.UserId).IsRequired();
            b.Property(x => x.TokenHash).IsRequired().HasMaxLength(64);
            b.HasIndex(x => x.TokenHash).IsUnique();
        });
    }
}