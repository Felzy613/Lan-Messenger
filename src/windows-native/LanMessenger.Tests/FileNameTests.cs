using LanMessenger.Core.Persistence;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// A Mac allows names Windows cannot save. The file was refused here while the
// sender's bubble said Sent.
[TestClass]
public sealed class FileNameTests
{
    [DataTestMethod]
    [DataRow("report.pdf", "report.pdf")]
    [DataRow("What next?.pdf", "What next_.pdf")]
    [DataRow("a<b>c:d\"e|f*g.txt", "a_b_c_d_e_f_g.txt")]
    [DataRow("line\nbreak\t.txt", "line_break_.txt")]
    [DataRow("notes.txt:draft", "notes.txt_draft")]
    [DataRow("trailing dots...", "trailing dots")]
    [DataRow("trailing space ", "trailing space")]
    [DataRow("...", "file")]
    [DataRow("CON", "_CON")]
    [DataRow("nul.txt", "_nul.txt")]
    [DataRow("Aux.tar.gz", "_Aux.tar.gz")]
    [DataRow("COM1 .log", "_COM1 .log")]
    [DataRow("lpt³", "_lpt³")]
    [DataRow("console.txt", "console.txt")]
    [DataRow("COM10.txt", "COM10.txt")]
    [DataRow("שלום 👋.txt", "שלום 👋.txt")]
    public void ANameFromAMacBecomesOneWindowsCanSave(string sent, string saved) =>
        Assert.AreEqual(saved, WindowsFileName.Make(sent));

    [TestMethod]
    public void ALongNameIsShortenedAndKeepsItsExtension()
    {
        var name = WindowsFileName.Make(new string('x', 250) + ".docx");
        Assert.AreEqual(WindowsFileName.MaxLength, name.Length);
        StringAssert.EndsWith(name, "x.docx");
        // A name cut in half in the middle of an emoji is not valid text.
        var emoji = WindowsFileName.Make("x" + string.Concat(Enumerable.Repeat("👋", 150)) + ".png");
        Assert.IsFalse(char.IsHighSurrogate(emoji[^5]), emoji);
        Assert.IsTrue(emoji.Length <= WindowsFileName.MaxLength);
        Assert.IsTrue(WindowsFileName.Make("a." + new string('y', 300)).Length <= WindowsFileName.MaxLength);
    }

    /// <summary>Asked of the file system itself rather than of our own table.</summary>
    [TestMethod]
    public void EveryResultCanBeCreatedUnderExactlyThatName()
    {
        var dir = Directory.CreateTempSubdirectory("lm-names-").FullName;
        try
        {
            foreach (var sent in new[] { "a?b.txt", "x:y", "NUL.txt", "com1", "end. .", new string('n', 300) + ".txt" })
            {
                var id = Guid.NewGuid().ToString("N");
                var transfer = FileTransferStore.Shared.BeginIncoming(id, sent, 1, "10.0.0.1", "k", dir);
                Assert.IsNotNull(transfer, sent);
                var key = new TransferKey("10.0.0.1", id);
                FileTransferStore.Shared.AppendChunk([1], key);
                var path = FileTransferStore.Shared.FinalizeIncoming(key, dir);
                Assert.IsNotNull(path, sent);
                CollectionAssert.Contains(Directory.GetFiles(dir), path, sent);
                Assert.AreEqual(1, new FileInfo(path).Length, sent);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
