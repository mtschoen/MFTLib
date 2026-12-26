using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The cases bound to one operating system; the other file holds what behaves alike on every one.
public partial class ElevatedEntryPointTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(false, "")]
    [DataRow(true, "")]
    [DataRow(true, "NUL")]
    [DataRow(true, "CON")]
    [DataRow(true, "COM1")]
    [DataRow(true, "NUL.txt")]
    [DataRow(true, "LPT\u00b9")]
    public Task RunBrokerIfRequested_BrokerModeWithDiagFlag_OwnsTheActiveLogOnWindows(bool extendedLength,
        string directoryName)
    {
        return AssertDiagFlagEnablesDiagnosticsAsync(extendedLength, directoryName, brokerPath =>
            Assert.ThrowsExactly<IOException>(() => File.Move(brokerPath, brokerPath + ".moved"),
                "The active broker log must remain owned by its original handle."));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DynamicData(nameof(InvalidWindowsDiagnosticsArguments))]
    public void RunBrokerIfRequested_InvalidWindowsDiagnosticsPath_HandlesModeWithoutRunningBroker(string[] arguments)
    {
        AssertInvalidDiagnosticsPathIsRefused(arguments);
    }

    public static IEnumerable<object[]> InvalidWindowsDiagnosticsArguments()
    {
        var extendedDirectory = @"\\?\" + InvalidDiagnosticsDirectory;
        yield return [new[] { "--broker", "--diag", "--diag-log",
            Path.Combine(extendedDirectory, "..", BrokerDiagnostics.LogFileName) }];
        yield return [new[] { "--broker", "--diag", "--diag-log",
            Path.Combine(extendedDirectory, "bad?directory", BrokerDiagnostics.LogFileName) }];
        yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(InvalidDiagnosticsDirectory, new string('a', 40000), BrokerDiagnostics.LogFileName) }];
        foreach (var reservedName in new[] { "NUL", "CON", "COM1", "NUL.txt", "PRN", "AUX", "LPT9", "COM3", "con", "Aux.txt", "COM\u00b9", "COM\u00b2", "COM\u00b3", "LPT\u00b3", "CONIN$", "CONOUT$", "CONOUT$.txt" })
        {
            yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(InvalidDiagnosticsDirectory, reservedName, BrokerDiagnostics.LogFileName) }];
        }

        foreach (var root in new[]
                 {
                     @"\\.\NUL", @"\\.\CON", @"\\.\pipe\x", @"\\.\PhysicalDrive0",
                     @"\\.\GLOBALROOT\Device\HarddiskVolume1", @"\\server\share", @"\\?\UNC\server\share",
                     @"\\?\GLOBALROOT\Device\HarddiskVolume1", @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}",
                     @"\??\C:", "//./NUL", "//server/share", "//?/UNC/server/share", "//?/C:"
                 })
        {
            yield return [new[] { "--broker", "--diag", "--diag-log", root + @"\" + BrokerDiagnostics.LogFileName }];
        }

        yield return [new[] { "--broker", "--diag", "--diag-log", "C:relative.log" }];
        yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(Path.GetTempPath(), "bad|name.log") }];
        yield return [new[] { "--broker", "--diag", "--diag-log", Path.Combine(Path.GetTempPath(), "bad?directory", "broker-diagnostics.ui.log") }];
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public Task RunBrokerIfRequested_HardLinkedBrokerLog_IsNotWritten_Issue780()
    {
        return AssertOccupiedBrokerLogIsNotWrittenAsync("hardlink");
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("symbolic-link")]
    [DataRow("dangling-symbolic-link")]
    public Task RunBrokerIfRequested_SymbolicLinkedBrokerLog_IsNotWritten_Issue780(string kind)
    {
        return AssertOccupiedBrokerLogIsNotWrittenAsync(kind);
    }
}
