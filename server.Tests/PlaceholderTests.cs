// Test del server (xUnit). Segnaposto: i veri test arrivano con il passo 1e (WebApplicationFactory, DB temporaneo, modello finto).

namespace Eren.Server.Tests;

public class PlaceholderTests
{
    [Fact]
    public async Task Health_risponde_ok()
    {
        // database TEMPORANEO: i test non toccano mai quello vero
        var databaseFile = Path.Combine(Path.GetTempPath(), $"eren-test-{Guid.NewGuid():N}.db");
        try
        {
            await using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder
                  .UseSetting("Database:Path", databaseFile)
                  .UseSetting("LmStudio:Model", "modello-finto") // la configurazione deve essere valida
                    .UseSetting("LmStudio:ManageLmStudio", "false")); // i test non devono MAI lanciare il vero lms
            var response = await factory.CreateClient().GetAsync("/health", TestContext.Current.CancellationToken);
            Assert.True(response.IsSuccessStatusCode);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // rilascia il file (serve su Windows)
            foreach (var file in new[] { databaseFile, databaseFile + "-wal", databaseFile + "-shm" })
                File.Delete(file);
        }
    }
}