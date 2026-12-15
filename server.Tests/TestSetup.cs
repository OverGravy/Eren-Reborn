// Impostazioni valide per TUTTI i test, prima che parta il primo: i server di prova scrivono i log in una cartella temporanea,
// non in logs/server/ (altrimenti ogni "dotnet test" riempie il log vero con decine di avvii di prova e rende illeggibile quello vero).

using System.Runtime.CompilerServices;

namespace Eren.Server.Tests;

internal static class TestSetup
{
    /// <summary>La cartella dei log dei test (Log:Directory si può dare anche come variabile d'ambiente Log__Directory).</summary>
    public static readonly string LogDirectory = Path.Combine(Path.GetTempPath(), "eren-test-logs");

    [ModuleInitializer]
    internal static void RedirectLogs() => Environment.SetEnvironmentVariable("Log__Directory", LogDirectory);
}
