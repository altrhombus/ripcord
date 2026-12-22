using Ripcord.Core.Consoles;
using Ripcord.Presentation.Consoles;
using Ripcord.Presentation.Threading;
using Xunit;

namespace Ripcord.Presentation.Tests;

/// <summary>What the card's menu and dialogs say, and which detail rows exist at all.</summary>
public class ConsoleCardCopyTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 13, 12, 0, 0, TimeSpan.Zero);

    private static ConsoleCardViewModel Card(PairedConsole console)
        => new(console, new ImmediateUiDispatcher(), () => Now);

    private static PairedConsole Console(
        string? nickname = null,
        string? reportedName = null,
        string? hostId = null,
        string? systemVersion = null,
        DateTimeOffset? lastConnected = null)
        => new(Id: "host-id", Name: "PlayStation 5", Host: "10.0.0.7", Platform: "Ps5", CredentialBlob: "")
        {
            Nickname = nickname,
            ReportedName = reportedName,
            HostId = hostId,
            SystemVersion = systemVersion,
            LastConnectedUtc = lastConnected,
        };

    private static IReadOnlyList<string> LabelsOf(PairedConsole console)
        => [.. ConsoleCardCopy.Details(Card(console)).Select(detail => detail.Label)];

    [Fact]
    public void AConsoleThatKnowsNothingAboutItselfStillHasFourRows()
    {
        // Name, console, address and status always resolve, so the dialog is never empty.
        IReadOnlyList<ConsoleDetail> rows = ConsoleCardCopy.Details(Card(Console()));

        Assert.Equal(4, rows.Count);
        Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Label)));
        Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.Value)));
    }

    [Fact]
    public void OptionalFactsAppearOnlyWhenThereIsSomethingToShow()
    {
        // Not every record carries these, and a missing one gets no row.
        IReadOnlyList<ConsoleDetail> rows = ConsoleCardCopy.Details(Card(Console(
            reportedName: "Living Room PS5",
            hostId: "ABCD1234",
            systemVersion: "25.02",
            lastConnected: Now.AddMinutes(-30))));

        // Seven, not eight: with no nickname, DisplayName is the reported name, so that row is suppressed.
        Assert.Equal(7, rows.Count);
        Assert.Contains(rows, row => row.Value == "ABCD1234");
        Assert.Contains(rows, row => row.Value == "25.02");
        Assert.DoesNotContain(rows, row => row.Label == "Reported name");
    }

    [Fact]
    public void EmptyStringsCountAsAbsentRatherThanAsAValue()
    {
        Assert.Equal(4, LabelsOf(Console(reportedName: "", hostId: "", systemVersion: "")).Count);
    }

    [Fact]
    public void TheReportedNameIsOmittedWhenItIsAlreadyTheNameOnScreen()
    {
        IReadOnlyList<ConsoleDetail> same = ConsoleCardCopy.Details(Card(Console(reportedName: "PlayStation 5")));
        Assert.Equal(4, same.Count);

        // But it gets its row once the user has renamed the console, because then the two disagree.
        IReadOnlyList<ConsoleDetail> renamed = ConsoleCardCopy.Details(
            Card(Console(nickname: "Upstairs", reportedName: "PlayStation 5")));

        Assert.Equal(5, renamed.Count);
        Assert.Contains(renamed, row => row.Value == "PlayStation 5");
    }

    [Fact]
    public void EveryPieceOfCopyResolvesToSomething()
    {
        // A missing .resx entry returns null from the generated accessor and does not throw.
        string[] all =
        [
            ConsoleCardCopy.MenuRename, ConsoleCardCopy.MenuDetails, ConsoleCardCopy.MenuRemove,
            ConsoleCardCopy.DetailsClose, ConsoleCardCopy.RenameTitle, ConsoleCardCopy.RenameExplanation,
            ConsoleCardCopy.RenameHint, ConsoleCardCopy.RenameSave, ConsoleCardCopy.Cancel,
            ConsoleCardCopy.Ok, ConsoleCardCopy.RenameFailed, ConsoleCardCopy.RemoveFailed,
            ConsoleRemoval.UndoLabel,
        ];

        Assert.All(all, piece => Assert.False(string.IsNullOrWhiteSpace(piece)));
    }
}
