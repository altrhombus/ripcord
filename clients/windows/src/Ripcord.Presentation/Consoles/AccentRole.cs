namespace Ripcord.Presentation.Consoles;

/// <summary>
/// Which accent slot a surface carries. A semantic token, never a colour: each front end maps it to its own
/// palette (in the dotnet client, <c>Styles/Ripcord.xaml</c>). Distinct from <see cref="ConsoleVendor"/>,
/// which says who makes the console.
/// </summary>
public enum AccentRole
{
    PlayStation,
    Xbox,
    Nintendo,
}
