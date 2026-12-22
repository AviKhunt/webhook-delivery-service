using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Hookline.Infrastructure.Persistence;

/// <summary>Lets <c>dotnet ef</c> build the model without starting an application or a database.</summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<HooklineDbContext>
{
    public HooklineDbContext CreateDbContext(string[] args) => new(
        new DbContextOptionsBuilder<HooklineDbContext>()
            .UseNpgsql("Host=localhost;Database=hookline")
            .UseSnakeCaseNamingConvention()
            .Options);
}
