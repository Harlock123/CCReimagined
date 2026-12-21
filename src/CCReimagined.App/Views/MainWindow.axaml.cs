using System.ComponentModel;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CCReimagined.App.ViewModels;

namespace CCReimagined.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as MainViewModel);
        Attach(DataContext as MainViewModel);

        // The tab's editor is built the first time the tab is shown, so this waits for that.
        TableScriptEditor.Loaded += (_, _) => TurnOffLinks(TableScriptEditor);
    }

    /// <summary>
    /// The editor underneath marks URLs and email addresses as links, drawn in a dark blue that
    /// barely shows on a dark theme. In a script they are values in INSERTs, not links.
    /// </summary>
    private static void TurnOffLinks(Control editor)
    {
        foreach (var inner in editor.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>())
        {
            inner.Options.EnableHyperlinks = false;
            inner.Options.EnableEmailHyperlinks = false;
        }
    }

    private MainViewModel? _viewModel;

    private void Attach(MainViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
            return;

        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = viewModel;

        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    /// <summary>
    /// Puts a freshly generated class or table script at its first line.
    ///
    /// The editor keeps the scroll position it had, so generating a second class left the
    /// viewport wherever the previous one was scrolled to — usually past the end of a shorter
    /// file, which shows as an empty editor and reads as a failed generation.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var editorName = e.PropertyName switch
        {
            nameof(MainViewModel.GeneratedCode) => nameof(GeneratedCodeEditor),
            nameof(MainViewModel.TableScript) => nameof(TableScriptEditor),
            _ => null,
        };

        if (editorName is null)
            return;

        // Generating also brings the output tab forward, and a tab's content is not built
        // until it is shown. Posting at Background priority lets that happen first —
        // scrolling now would reach a control whose editor does not exist yet, and be
        // silently dropped.
        Dispatcher.UIThread.Post(
            () =>
            {
                var editor = editorName == nameof(GeneratedCodeEditor) ? GeneratedCodeEditor : TableScriptEditor;
                if (editor is null || string.IsNullOrEmpty(editor.Text))
                    return;

                editor.CaretIndex = 0;
                editor.ScrollToLine(1);
            },
            DispatcherPriority.Background);
    }
}
