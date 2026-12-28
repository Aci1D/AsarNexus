namespace AsarNexus.Launcher.ViewModels;

/// <summary>
/// The exact 5 navigation rail destinations in the AsarNexus Launcher shell.
/// Zero extra tabs; ordinal order drives directional <c>M3SharedAxisTransition</c> (Y axis).
/// </summary>
public enum NavSection
{
    Launch = 0,
    Coop = 1,
    Resources = 2,
    Diagnostics = 3,
    About = 4,
}
