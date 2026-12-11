using System.IO;
using NoteApp.Services;

namespace NoteApp.Tests.Services;

// One NoteApp per data folder: a second start asks the first to show itself.
public class SingleInstanceTests
{
    [Fact]
    public void The_same_folder_gets_the_same_name_however_it_is_written()
    {
        var folder = Path.Combine(Path.GetTempPath(), "NoteApp.Tests", "Data");

        Assert.Equal(SingleInstance.NameFor(folder), SingleInstance.NameFor(folder.ToLowerInvariant() + Path.DirectorySeparatorChar));
        Assert.NotEqual(SingleInstance.NameFor(folder), SingleInstance.NameFor(folder + "2"));
    }

    [Fact]
    public void A_second_start_on_the_same_folder_shows_the_first_and_is_not_first()
    {
        var folder = Path.Combine(Path.GetTempPath(), "NoteApp.Tests", $"instance-{Guid.NewGuid()}");
        using var shown = new ManualResetEventSlim();
        using var first = new SingleInstance(folder, shown.Set);

        using (var second = new SingleInstance(folder, () => { }))
            Assert.False(second.IsFirst);

        Assert.True(first.IsFirst);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)));
    }

    // A test instance (its own NOTEAPP_DataFolder) runs beside the real one.
    [Fact]
    public void Another_folder_is_another_instance()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoteApp.Tests");
        using var real = new SingleInstance(Path.Combine(root, $"real-{Guid.NewGuid()}"), () => { });
        using var test = new SingleInstance(Path.Combine(root, $"test-{Guid.NewGuid()}"), () => { });

        Assert.True(real.IsFirst);
        Assert.True(test.IsFirst);
    }
}
