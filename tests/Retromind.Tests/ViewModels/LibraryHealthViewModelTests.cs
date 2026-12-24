using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class LibraryHealthViewModelTests
{
    [Fact]
    public async Task F28J02_FindingKeepsFullTextAndColumnWidthsAcrossFiltersAndChecks()
    {
        using var root = new TemporaryDirectory();
        var library = root.CreateDirectory("Library");
        var title = "Synthetic game " + new string('A', 390);
        var path = root.GetPath("folder", new string('f', 180), new string('n', 180) + ".exe");
        var item = new MediaItem(title)
        {
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = path }]
        };
        var originalCulture = Strings.Culture;
        Strings.Culture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
        try
        {
            using var model = new LibraryHealthViewModel(new LibraryHealthService(root.RootPath, library),
                [new MediaNode("Games") { Items = [item] }]);
            Assert.Equal("Abbrechen", model.CancelText);
            await model.LoadAsync();
            var row = Assert.Single(model.VisibleIssues, issue => issue.Issue.Reason == LibraryHealthIssueReason.LaunchFileMissing);
            model.SelectedIssue = row;
            Assert.Contains(title, row.FullText);
            Assert.Contains(path, row.FullText);
            Assert.True(model.HasSelectedIssue);
            string? report = null;
            model.RequestCopy += text => { report = text; return Task.CompletedTask; };
            await model.CopyReportCommand.ExecuteAsync(null);
            Assert.Contains(path, report);
            for (var column = 0; column < 3; column++) model.ResizeColumn(column, 360 + 40 * column);
            var expected = new[] { model.TypeWidth, model.OwnerWidth, model.LocationWidth };
            model.SelectedFilter = model.FilterOptions.Single(filter => filter.Kind == LibraryHealthIssueKind.MissingLaunchFile);
            await model.ScanCommand.ExecuteAsync(null);
            Assert.Equal(expected, new[] { model.TypeWidth, model.OwnerWidth, model.LocationWidth });
            Assert.Equal(row.FullText, Assert.Single(model.VisibleIssues).FullText);
            model.ResizeColumn(0, -20);
            model.ResizeColumn(2, 2000);
            Assert.Equal(100, model.TypeWidth.Value);
            Assert.Equal(1600, model.LocationWidth.Value);
        }
        finally { Strings.Culture = originalCulture; }
    }
}
