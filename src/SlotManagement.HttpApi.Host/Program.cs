using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Events;

namespace SlotManagement;

public class Program
{
    public async static Task<int> Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
#if DEBUG
            .MinimumLevel.Debug()
#else
            .MinimumLevel.Information()
#endif
            .MinimumLevel.Override("Microsoft", LogEventLevel.Information)
            .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Async(c => c.File("Logs/logs.txt"))
            .WriteTo.Async(c => c.Console())
            .CreateLogger();

        try
        {
            Log.Information("Starting SlotManagement.HttpApi.Host.");
            var builder = WebApplication.CreateBuilder(args);
            builder.Host.AddAppSettingsSecretsJson()
                .UseAutofac()
                .UseSerilog();
            await builder.AddApplicationAsync<SlotManagementHttpApiHostModule>();
            var app = builder.Build();
            await app.InitializeApplicationAsync();
            // Ensure database migrations and seed data are applied at startup to avoid
            // "Invalid object name 'AbpSettings'" errors when the DB schema is missing.
            try
            {
                using (var scope = app.Services.CreateScope())
                {
                    var migrator = scope.ServiceProvider.GetService<SlotManagement.Data.SlotManagementDbMigrationService>();
                    if (migrator != null)
                    {
                        await migrator.MigrateAsync();
                    }

                    // As a fallback for development, ensure the SlotManagementDbContext database is created
                    // from the current model when migrations do not create the ABP/module tables.
                    var dbCtxType = Type.GetType("SlotManagement.EntityFrameworkCore.SlotManagementDbContext, SlotManagement.EntityFrameworkCore");
                    if (dbCtxType != null)
                    {
                        var dbCtx = scope.ServiceProvider.GetService(dbCtxType);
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
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to run DB migrator or ensure DB creation during host startup. The application will continue but may fail if the database schema is missing.");
            }

            await app.RunAsync();
            return 0;
        }
        catch (Exception ex)
        {
            if (ex is HostAbortedException)
            {
                throw;
            }

            Log.Fatal(ex, "Host terminated unexpectedly!");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}
