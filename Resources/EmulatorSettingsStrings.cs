using Avalonia.Data.Converters;
using Retromind.Models;

namespace Retromind.Resources;

public static class EmulatorSettingsStrings
{
    private static string Get(string key) =>
        Strings.ResourceManager.GetString("Settings.Emulators." + key, Strings.Culture) ?? key;

    public static string Profiles => Get(nameof(Profiles));
    public static string SelectProfile => Get(nameof(SelectProfile));
    public static string AddProfile => Get(nameof(AddProfile));
    public static string RemoveProfile => Get(nameof(RemoveProfile));
    public static string General => Get(nameof(General));
    public static string ProfileName => Get(nameof(ProfileName));
    public static string Program => Get(nameof(Program));
    public static string BrowseProgram => Get(nameof(BrowseProgram));
    public static string ProgramEmpty => Get(nameof(ProgramEmpty));
    public static string Arguments => Get(nameof(Arguments));
    public static string ArgumentsHint => Get(nameof(ArgumentsHint));
    public static string WindowsCompatibility => Get(nameof(WindowsCompatibility));
    public static string SeparateWindowsEnvironment => Get(nameof(SeparateWindowsEnvironment));
    public static string WindowsEnvironmentHint => Get(nameof(WindowsEnvironmentHint));
    public static string StartTypeHint => Get(nameof(StartTypeHint));
    public static string DefaultWineVersion => Get(nameof(DefaultWineVersion));
    public static string DefaultProtonVersion => Get(nameof(DefaultProtonVersion));
    public static string NoRunnerDefault => Get(nameof(NoRunnerDefault));
    public static string MissingRunnerDefault => Get(nameof(MissingRunnerDefault));
    public static string MultipleDiscs => Get(nameof(MultipleDiscs));
    public static string Playlist => Get(nameof(Playlist));
    public static string PlaylistHint => Get(nameof(PlaylistHint));
    public static string Advanced => Get(nameof(Advanced));
    public static string DataLocations => Get(nameof(DataLocations));
    public static string DataLocationsHint => Get(nameof(DataLocationsHint));
    public static string ConfigFolder => Get(nameof(ConfigFolder));
    public static string DataFolder => Get(nameof(DataFolder));
    public static string CacheFolder => Get(nameof(CacheFolder));
    public static string StateFolder => Get(nameof(StateFolder));
    public static string PortableConfiguration => Get(nameof(PortableConfiguration));
    public static string PortableData => Get(nameof(PortableData));
    public static string PortableHome => Get(nameof(PortableHome));
    public static string PortableHint => Get(nameof(PortableHint));
    public static string AdditionalPrograms => Get(nameof(AdditionalPrograms));
    public static string AdditionalProgramsHint => Get(nameof(AdditionalProgramsHint));
    public static string AddProgram => Get(nameof(AddProgram));
    public static string RemoveProgram => Get(nameof(RemoveProgram));
    public static string Environment => Get(nameof(Environment));
    public static string EnvironmentHint => Get(nameof(EnvironmentHint));
    public static string VariableName => Get(nameof(VariableName));
    public static string RemoveVariable => Get(nameof(RemoveVariable));

    public static IValueConverter RunnerLabel { get; } =
        new FuncValueConverter<EmulatorConfig.RunnerIntent, string>(value => Get(value switch
        {
            EmulatorConfig.RunnerIntent.Wine => "Wine",
            EmulatorConfig.RunnerIntent.UmuProton => "UmuProton",
            EmulatorConfig.RunnerIntent.Generic => "Generic",
            _ => "Auto"
        }));

    public static IValueConverter DataLocationLabel { get; } =
        new FuncValueConverter<EmulatorConfig.XdgOverrideMode, string>(value => Get(value switch
        {
            EmulatorConfig.XdgOverrideMode.Host => "Host",
            EmulatorConfig.XdgOverrideMode.Custom => "Custom",
            _ => "Inherit"
        }));
}
