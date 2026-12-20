using System.IO;
using System.Windows;

namespace Ajp.Remote.Capture.Windows.Tests;

/// <summary>Uses in-memory data objects only: the suite never touches the clipboard of whoever runs it.</summary>
[TestClass]
public sealed class WindowsClipboardTests
{
    [TestMethod]
    public void ContentMarkedByItsOwnerIsPrivate()
    {
        Assert.IsFalse(WindowsClipboard.IsMarkedPrivate(new DataObject(DataFormats.UnicodeText, "texto")));
        Assert.IsTrue(WindowsClipboard.IsMarkedPrivate(With("ExcludeClipboardContentFromMonitorProcessing", 1)));
        Assert.IsTrue(WindowsClipboard.IsMarkedPrivate(With("Clipboard Viewer Ignore", 1)));
        foreach (var format in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
        {
            Assert.IsTrue(WindowsClipboard.IsMarkedPrivate(With(format, 0)), format);
            Assert.IsFalse(WindowsClipboard.IsMarkedPrivate(With(format, 1)), format);
        }
    }

    private static DataObject With(string format, int value)
    {
        var data = new DataObject(DataFormats.UnicodeText, "senha");
        data.SetData(format, new MemoryStream(BitConverter.GetBytes(value)));
        return data;
    }
}
