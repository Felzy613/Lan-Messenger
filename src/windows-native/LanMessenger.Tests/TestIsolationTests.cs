using LanMessenger.Core.Persistence;
using LanMessenger.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// The suite runs as the same user as the installed app, so a path that
// resolves to %APPDATA% is the live app's file. Both the history file and
// client.log were written by the test host before every persistence singleton
// asked TestIsolation where to go. Mirrors TestIsolationTests.swift.
[TestClass]
public sealed class TestIsolationTests
{
    private static readonly string RealAppDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanMessenger");
    private static readonly string Temp = Path.GetTempPath();

    private static void AssertScratch(string path)
    {
        StringAssert.StartsWith(path, Temp, StringComparison.OrdinalIgnoreCase);
        Assert.IsFalse(path.StartsWith(RealAppDir, StringComparison.OrdinalIgnoreCase), path);
    }

    [TestMethod]
    public void TheSuiteIsRecognisedAsATestRun() =>
        Assert.IsTrue(TestIsolation.IsActive);

    /// <summary>
    /// Only the logger's own tests set the override; everything else — every
    /// MessagingService and remote-desktop test — logs through the default.
    /// </summary>
    [TestMethod]
    public void WithNoOverrideTheLoggerWritesToScratch()
    {
        var saved = LanLogger.TestLogDirectoryOverride;
        LanLogger.TestLogDirectoryOverride = null;
        try
        {
            AssertScratch(LanLogger.LogsDirectory);
            foreach (var channel in Enum.GetValues<LanLogger.LogChannel>())
                AssertScratch(LanLogger.LogPathFor(channel));

            var marker = $"isolation-{Guid.NewGuid():N}";
            LanLogger.Info("TestIsolation", marker);
            var written = File.ReadAllText(
                Path.Combine(TestIsolation.ScratchPath("logs"), "client.log"));
            StringAssert.Contains(written, marker);
        }
        finally
        {
            LanLogger.TestLogDirectoryOverride = saved;
        }
    }

    [TestMethod]
    public void ConfigAndTheFilesFiledUnderItLiveInScratch()
    {
        var store = ConfigStore.Shared;
        AssertScratch(store.AppDataDirectory);
        AssertScratch(store.HistoryFilePath);
        AssertScratch(store.InboxDirectory);
        AssertScratch(store.UpdateStagingDirectory);
        AssertScratch(store.LogsDirectory);
    }

    /// <summary>
    /// A damaged config is logged while <c>ConfigStore.Shared</c> is still being
    /// made, so a logger that asks a store for its folder finds none and the app
    /// never starts. Running it here cannot show that, because in a test run the
    /// logger has a folder of its own; what its set-up calls can be read.
    /// </summary>
    [TestMethod]
    public void TheLoggerNeedsNoneOfTheStoresThatLogWhileLoading()
    {
        var setup = typeof(LanLogger).TypeInitializer!;
        var il = setup.GetMethodBody()!.GetILAsByteArray()!;
        var used = new HashSet<Type?>();
        for (var i = 0; i + 4 < il.Length; i++)
        {
            if (il[i] is not (0x28 or 0x6F or 0x73)) continue;   // call, callvirt, newobj
            try { used.Add(setup.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1))?.DeclaringType); }
            catch (Exception ex) when (ex is ArgumentException or BadImageFormatException) { }   // not an instruction
        }
        Assert.IsTrue(used.Contains(typeof(AppDataFolder)), "the scan found nothing");
        foreach (var store in new[] { typeof(ConfigStore), typeof(HistoryStore), typeof(Core.Crypto.KeyManager) })
            Assert.IsFalse(used.Contains(store), store.Name);
    }
}
