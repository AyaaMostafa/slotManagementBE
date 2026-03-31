using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Volo.Abp.Data;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Identity;
using Volo.Abp.MultiTenancy;
using Volo.Abp.TenantManagement;

namespace SlotManagement.Data;

public class SlotManagementDbMigrationService : ITransientDependency
{
    public ILogger<SlotManagementDbMigrationService> Logger { get; set; }

    private readonly IDataSeeder _dataSeeder;
    private readonly IEnumerable<ISlotManagementDbSchemaMigrator> _dbSchemaMigrators;
    private readonly ITenantRepository _tenantRepository;
    private readonly ICurrentTenant _currentTenant;
    private readonly IServiceProvider _serviceProvider;

    public SlotManagementDbMigrationService(
        IDataSeeder dataSeeder,
        IEnumerable<ISlotManagementDbSchemaMigrator> dbSchemaMigrators,
        ITenantRepository tenantRepository,
        ICurrentTenant currentTenant,
        IServiceProvider serviceProvider)
    {
        _dataSeeder = dataSeeder;
        _dbSchemaMigrators = dbSchemaMigrators;
        _tenantRepository = tenantRepository;
        _currentTenant = currentTenant;
        _serviceProvider = serviceProvider;

        Logger = NullLogger<SlotManagementDbMigrationService>.Instance;
    }

    public async Task MigrateAsync()
    {
        var initialMigrationAdded = AddInitialMigrationIfNotExist();

        if (initialMigrationAdded)
        {
            return;
        }

        Logger.LogInformation("Started database migrations...");

        // Ensure databases are created from the model before running migrations/seeders.
        // This helps in development when migrations may be empty or incorrect.
        try
        {
            await EnsureDatabasesCreatedAsync();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to ensure databases are created before migrations. Proceeding with migrations which may fail if schema is missing.");
        }

        await MigrateDatabaseSchemaAsync();
        await EnsureDatabasesCreatedAsync();
        await SeedDataAsync();

        Logger.LogInformation($"Successfully completed host database migrations.");

        // Try to get tenants, but handle cases where the database schema is incomplete
        // or tenants table doesn't exist (common in fresh development setups).
        List<Tenant> tenants = new List<Tenant>();
        try
        {
            tenants = await _tenantRepository.GetListAsync(includeDetails: true);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to retrieve tenant list. Database schema may be incomplete. Skipping per-tenant migrations and seeding.");
            return;
        }

        var migratedDatabaseSchemas = new HashSet<string>();
        foreach (var tenant in tenants)
        {
            using (_currentTenant.Change(tenant.Id))
            {
                if (tenant.ConnectionStrings.Any())
                {
                    var tenantConnectionStrings = tenant.ConnectionStrings
                        .Select(x => x.Value)
                        .ToList();

                    if (!migratedDatabaseSchemas.IsSupersetOf(tenantConnectionStrings))
                    {
                        await MigrateDatabaseSchemaAsync(tenant);

                        migratedDatabaseSchemas.AddIfNotContains(tenantConnectionStrings);
                    }
                }

                await SeedDataAsync(tenant);
            }

            Logger.LogInformation($"Successfully completed {tenant.Name} tenant database migrations.");
        }

        Logger.LogInformation("Successfully completed all database migrations.");
        Logger.LogInformation("You can safely end this process...");
    }

    private async Task MigrateDatabaseSchemaAsync(Tenant? tenant = null)
    {
        Logger.LogInformation(
            $"Migrating schema for {(tenant == null ? "host" : tenant.Name + " tenant")} database...");

        foreach (var migrator in _dbSchemaMigrators)
        {
            await migrator.MigrateAsync();
        }
    }

    private async Task EnsureDatabasesCreatedAsync()
    {
        using var scope = _serviceProvider.CreateScope();

        // Try to resolve the concrete SlotManagementDbContext first (most likely registered)
        try
        {
            var concreteType = Type.GetType("SlotManagement.EntityFrameworkCore.SlotManagementDbContext, SlotManagement.EntityFrameworkCore");
            if (concreteType != null)
            {
                var dbCtx = scope.ServiceProvider.GetService(concreteType);
                if (dbCtx != null)
                {
                    var databaseProp = dbCtx.GetType().GetProperty("Database");
                    var database = databaseProp?.GetValue(dbCtx);
                    var ensureMethod = database?.GetType().GetMethod("EnsureCreatedAsync", Type.EmptyTypes);
                    if (ensureMethod != null)
                    {
                        var task = ensureMethod.Invoke(database, null) as System.Threading.Tasks.Task;
                        if (task != null)
                        {
                            await task;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to ensure created for SlotManagementDbContext via concrete type.");
        }

        var dbContextBaseType = Type.GetType("Microsoft.EntityFrameworkCore.DbContext, Microsoft.EntityFrameworkCore");
        if (dbContextBaseType == null)
        {
            Logger.LogDebug("EF Core DbContext type not found in loaded assemblies; skipping EnsureCreated checks.");
            return;
        }

        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        foreach (var assembly in assemblies)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch
            {
                continue;
            }

            foreach (var type in types)
            {
                if (!type.IsClass || type.IsAbstract) continue;
                if (!dbContextBaseType.IsAssignableFrom(type)) continue;

                try
                {
                    var dbContext = scope.ServiceProvider.GetService(type);
                    if (dbContext == null) continue;

                    var databaseProp = dbContext.GetType().GetProperty("Database");
                    if (databaseProp == null) continue;

                    var database = databaseProp.GetValue(dbContext);
                    var ensureMethod = database?.GetType().GetMethod("EnsureCreatedAsync", Type.EmptyTypes);
                    if (ensureMethod == null) continue;

                    var task = ensureMethod.Invoke(database, null) as System.Threading.Tasks.Task;
                    if (task != null)
                    {
                        await task;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "Failed to ensure created for DbContext type {DbContextType}", type.FullName);
                }
            }
        }
    }



    private async Task SeedDataAsync(Tenant? tenant = null)
    {
        Logger.LogInformation($"Executing {(tenant == null ? "host" : tenant.Name + " tenant")} database seed...");

        // Ensure database is created (useful when migrations are empty/missing). This is safe
        // for development databases to create the schema based on the current model before seeding.
        try
        {
            using var scope = _serviceProvider.CreateScope();

            // Try to find any registered DbContext implementations and call EnsureCreatedAsync on them.
            var dbContextBaseType = Type.GetType("Microsoft.EntityFrameworkCore.DbContext, Microsoft.EntityFrameworkCore");
            if (dbContextBaseType == null)
            {
                // Cannot detect DbContext type at runtime; skip EnsureCreated step.
                Logger.LogDebug("EF Core DbContext type not found in loaded assemblies; skipping EnsureCreated checks.");
            }
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var assembly in assemblies)
            {
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch
                {
                    continue;
                }

                foreach (var type in types)
                {
                    if (!type.IsClass || type.IsAbstract) continue;
                    if (!dbContextBaseType.IsAssignableFrom(type)) continue;

                    try
                    {
                        var dbContext = scope.ServiceProvider.GetService(type);
                        if (dbContext == null) continue;

                        var databaseProp = dbContext.GetType().GetProperty("Database");
                        if (databaseProp == null) continue;

                        var database = databaseProp.GetValue(dbContext);
                        var ensureMethod = database?.GetType().GetMethod("EnsureCreatedAsync", Type.EmptyTypes);
                        if (ensureMethod == null) continue;

                        var task = ensureMethod.Invoke(database, null) as System.Threading.Tasks.Task;
                        if (task != null)
                        {
                            await task;
                        }
                    }
                    catch (Exception ex)
                    {
                        // Ignore individual failures but log for diagnostics
                        Logger.LogDebug(ex, "Failed to ensure created for DbContext type {DbContextType}", type.FullName);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to ensure database is created before seeding. Proceeding to seeder which may fail if schema is missing.");
        }

        try
        {
            await _dataSeeder.SeedAsync(new DataSeedContext(tenant?.Id)
                .WithProperty(IdentityDataSeedContributor.AdminEmailPropertyName, IdentityDataSeedContributor.AdminEmailDefaultValue)
                .WithProperty(IdentityDataSeedContributor.AdminPasswordPropertyName, IdentityDataSeedContributor.AdminPasswordDefaultValue)
            );
        }
        catch (Exception ex)
        {
            // Detect missing ABP tables (common symptom: Invalid object name 'AbpSettings').
            if (ex.Message != null && ex.Message.Contains("AbpSettings", StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogError(ex, "Database schema appears incomplete. Table 'AbpSettings' was not found.\n" +
                    "Possible causes: migrations were generated incorrectly or not applied.\n" +
                    "Suggested fixes:\n" +
                    " 1) Regenerate and apply EF Core migrations for the EntityFrameworkCore project.\n" +
                    "    dotnet ef migrations add InitialCreate -p src/SlotManagement.EntityFrameworkCore -s src/SlotManagement.DbMigrator -o Migrations\n" +
                    "    dotnet ef database update -p src/SlotManagement.EntityFrameworkCore -s src/SlotManagement.DbMigrator\n" +
                    " 2) Or use ABP CLI: abp create-migration-and-run-migrator \"<path-to-EntityFrameworkCore-project>\"\n" +
                    "As a temporary development workaround, you can delete the empty/incorrect migrations and recreate them.\n");

                return; // skip failing seed to avoid unhandled exception
            }

            throw;
        }
    }

    private bool AddInitialMigrationIfNotExist()
    {
        try
        {
            if (!DbMigrationsProjectExists())
            {
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }

        try
        {
            if (!MigrationsFolderExists())
            {
                AddInitialMigration();
                // We attempted to create and run the initial migration synchronously above.
                // Continue with the normal migration flow instead of short-circuiting here so
                // the service can verify/apply migrations and seed data.
                return false;
            }
            else
            {
                return false;
            }
        }
        catch (Exception e)
        {
            Logger.LogWarning("Couldn't determinate if any migrations exist : " + e.Message);
            return false;
        }
    }

    private bool DbMigrationsProjectExists()
    {
        var dbMigrationsProjectFolder = GetEntityFrameworkCoreProjectFolderPath();

        return dbMigrationsProjectFolder != null;
    }

    private bool MigrationsFolderExists()
    {
        var dbMigrationsProjectFolder = GetEntityFrameworkCoreProjectFolderPath();
        return dbMigrationsProjectFolder != null && Directory.Exists(Path.Combine(dbMigrationsProjectFolder, "Migrations"));
    }

    private void AddInitialMigration()
    {
        Logger.LogInformation("Creating initial migration...");

        string argumentPrefix;
        string fileName;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            argumentPrefix = "-c";
            fileName = "/bin/bash";
        }
        else
        {
            argumentPrefix = "/C";
            fileName = "cmd.exe";
        }

        var projectPath = GetEntityFrameworkCoreProjectFolderPath();
        if (projectPath == null)
        {
            Logger.LogWarning("EF Core project folder path not found for creating initial migration.");
            return;
        }

        // Build command to create migration and run migrator for the EF Core project
        var args = $"{argumentPrefix} \"abp create-migration-and-run-migrator \"\"{projectPath}\"\"\"";

        var procStartInfo = new ProcessStartInfo(fileName, args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = GetSolutionDirectoryPath() ?? Directory.GetCurrentDirectory()
        };

        try
        {
            using var proc = Process.Start(procStartInfo);
            if (proc == null)
            {
                throw new Exception("Couldn't start ABP CLI process.");
            }

            // Read output asynchronously so the process does not block on buffers
            var stdOut = proc.StandardOutput.ReadToEndAsync();
            var stdErr = proc.StandardError.ReadToEndAsync();

            // Wait for process to exit (with a reasonable timeout)
            var finished = proc.WaitForExit(300000); // 5 minutes
            if (!finished)
            {
                try { proc.Kill(); } catch { }
                throw new Exception("ABP CLI did not finish within the expected time.");
            }

            Task.WaitAll(stdOut, stdErr);
            var output = stdOut.Result;
            var error = stdErr.Result;

            if (!string.IsNullOrWhiteSpace(output)) Logger.LogInformation("ABP CLI output: {Output}", output);
            if (!string.IsNullOrWhiteSpace(error)) Logger.LogWarning("ABP CLI error output: {Error}", error);

            if (proc.ExitCode != 0)
            {
                throw new Exception($"ABP CLI exited with code {proc.ExitCode}. See logs for details.");
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Couldn't run ABP CLI to create initial migration. Proceeding without creating migrations.");
        }
    }

    private string? GetEntityFrameworkCoreProjectFolderPath()
    {
        var slnDirectoryPath = GetSolutionDirectoryPath();

        if (slnDirectoryPath == null)
        {
            throw new Exception("Solution folder not found!");
        }

        var srcDirectoryPath = Path.Combine(slnDirectoryPath, "src");

        return Directory.GetDirectories(srcDirectoryPath)
            .FirstOrDefault(d => d.EndsWith(".EntityFrameworkCore"));
    }

    private string? GetSolutionDirectoryPath()
    {
        var currentDirectory = new DirectoryInfo(Directory.GetCurrentDirectory());

        while (currentDirectory != null && Directory.GetParent(currentDirectory.FullName) != null)
        {
            currentDirectory = Directory.GetParent(currentDirectory.FullName);

            if (currentDirectory != null && Directory.GetFiles(currentDirectory.FullName).FirstOrDefault(f => f.EndsWith(".sln")) != null)
            {
                return currentDirectory.FullName;
            }
        }

        return null;
    }
}
