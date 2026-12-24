namespace iBackup.App.Views;

/// <summary>
/// A page whose work stops when it closes, so the user is asked before leaving it.
/// </summary>
public interface IWorkingPage
{
    /// <summary>Gets what to ask and what stopping means, or null when nothing would be lost.</summary>
    (string Title, string Text)? LeaveQuestion { get; }
}
