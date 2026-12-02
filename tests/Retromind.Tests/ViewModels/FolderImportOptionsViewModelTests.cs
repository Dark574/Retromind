using System.Globalization;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class FolderImportOptionsViewModelTests
{
    [Fact]
    public void Confirm_RequiresExtensionsOrTheExplicitOptIn()
    {
        var viewModel = new FolderImportOptionsViewModel();
        Assert.False(viewModel.IncludeFilesWithoutExtension);
        Assert.Contains("rom", viewModel.Extensions);
        Assert.True(viewModel.ConfirmCommand.CanExecute(null));

        viewModel.ExtensionsText = " , , ";
        Assert.Empty(viewModel.Extensions);
        Assert.False(viewModel.CanImport);
        Assert.False(viewModel.ConfirmCommand.CanExecute(null));

        viewModel.IncludeFilesWithoutExtension = true;
        Assert.True(viewModel.ConfirmCommand.CanExecute(null));
        Assert.Empty(viewModel.Extensions);

        viewModel.ExtensionsText = " .rom , , ISO ";
        Assert.Equal([".rom", "ISO"], viewModel.Extensions);
        Assert.True(viewModel.ConfirmCommand.CanExecute(null));
        viewModel.IncludeFilesWithoutExtension = false;
        Assert.True(viewModel.ConfirmCommand.CanExecute(null));

        viewModel.ExtensionsText = string.Empty;
        Assert.False(viewModel.ConfirmCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("de", "Auch Dateien ohne Dateiendung importieren", "Gib mindestens eine Dateiendung")]
    [InlineData("en", "Include files without a file extension", "Enter at least one file extension")]
    public void OptionAndValidationAreLocalized(string culture, string label, string validationStart)
    {
        var previous = Strings.Culture;
        try
        {
            Strings.Culture = CultureInfo.GetCultureInfo(culture);
            var viewModel = new FolderImportOptionsViewModel();
            Assert.Equal(label, viewModel.IncludeFilesWithoutExtensionText);
            Assert.StartsWith(validationStart, viewModel.SelectionRequiredText, StringComparison.Ordinal);
        }
        finally
        {
            Strings.Culture = previous;
        }
    }

    [Fact]
    public async Task Reimport_UsesTheExistingPathIdentityForExtensionlessItems()
    {
        using var temp = new TemporaryDirectory();
        temp.CreateFile("FirstGame", "first");
        var service = new ImportService();
        var firstImport = await service.ImportFromFolderAsync(temp.RootPath, [], includeFilesWithoutExtension: true);
        Assert.Single(firstImport);

        var secondPath = temp.CreateFile("SecondGame", "second");
        var secondImport = await service.ImportFromFolderAsync(temp.RootPath, [], includeFilesWithoutExtension: true);

        var added = Assert.Single(MainWindowViewModel.GetNewFolderImportItems(secondImport, firstImport));
        Assert.Equal(secondPath, added.GetPrimaryLaunchPath());
        Assert.Empty(MainWindowViewModel.GetNewFolderImportItems(secondImport, secondImport));
    }
}
