using LanMessenger.UI.Chat;
using LanMessenger.UI.Sidebar;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// The unsent draft has to survive editing a sent message. Mirrors
// ComposerTests.swift.
[TestClass]
public class EditDraftTests
{
    [TestMethod]
    public void TheDraftComesBackAfterAnEdit()
    {
        var draft = new EditDraft();
        draft.Begin("half a thought");
        Assert.IsTrue(draft.IsEditing);
        Assert.AreEqual("half a thought", draft.End());
        Assert.IsFalse(draft.IsEditing);
    }

    [TestMethod]
    public void GoingFromOneEditToAnotherKeepsTheDraft()
    {
        var draft = new EditDraft();
        draft.Begin("half a thought");
        draft.Begin("the text of message A");
        Assert.AreEqual("half a thought", draft.End());
    }

    [TestMethod]
    public void AnEmptyDraftComesBackEmpty()
    {
        var draft = new EditDraft();
        draft.Begin("");
        draft.Begin("the text of message A");
        Assert.AreEqual("", draft.End());
    }

    // Nothing was displaced, so there is nothing to put back: null, not "",
    // which would wipe whatever is being typed.
    [TestMethod]
    public void LeavingWithoutHavingEnteredChangesNothing()
    {
        var draft = new EditDraft();
        Assert.IsNull(draft.End());
        draft.Begin("one");
        draft.End();
        Assert.IsNull(draft.End());
    }
}

[TestClass]
public class ContactRemovalTests
{
    // The same words as macOS; ComposerTests.swift pins them there.
    [TestMethod]
    public void TheWarningSaysWhatWillBeLost() =>
        Assert.AreEqual(
            "Sam will be removed from your contacts, and all your messages with them will be "
            + "removed from this device. This cannot be undone.",
            ContactsDialog.RemovalWarning("Sam"));
}
