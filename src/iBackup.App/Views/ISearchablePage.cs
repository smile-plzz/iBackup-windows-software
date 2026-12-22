namespace iBackup.App.Views;

/// <summary>
/// A page with a search box that Ctrl+F can reach.
/// </summary>
public interface ISearchablePage
{
    /// <summary>Moves focus to the search box.</summary>
    void FocusSearch();
}
