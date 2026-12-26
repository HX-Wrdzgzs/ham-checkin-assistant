using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core.Parsing;

namespace HamCheckin.Native.App.Views.Pages;

public partial class QuickPage : Grid, IDisposable
{
    private const string InputOrigin = "main-input";
    private MainViewModel? _viewModel;
    private MainViewModel? _subscribedViewModel;
    private bool _synchronizingInput;
    private bool _imeComposing;
    private long _appliedInputRevision;

    internal Action<string>? NavigateRequested { get; set; }

    public QuickPage()
    {
        InitializeComponent();
        TextCompositionManager.AddPreviewTextInputStartHandler(InputBox, InputBox_TextInputStart);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(InputBox, InputBox_TextInputUpdate);
        TextCompositionManager.AddTextInputHandler(InputBox, InputBox_TextInput);
    }

    private void Page_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.InputDraftChanged -= ViewModel_InputDraftChanged;
        }

        _viewModel = e.NewValue as MainViewModel;
        _subscribedViewModel = _viewModel;
        if (_viewModel is not null)
        {
            _viewModel.InputDraftChanged += ViewModel_InputDraftChanged;
            SyncInputBox(_viewModel.InputDraft, moveCaretToEnd: false);
            EmptyGridScrollExtent.Wire(RecentGrid, _viewModel.Checkins);
        }
    }

    internal void SyncDraftFromViewModel() =>
        SyncInputBox(_viewModel?.InputDraft, moveCaretToEnd: false);

    internal bool IsInputKeyboardFocusWithin => InputBox.IsKeyboardFocusWithin;

    internal void FocusInput(bool selectAll)
    {
        if (selectAll)
        {
            InputBox.Focus();
            InputBox.SelectAll();
            return;
        }

        InputBox.Focus();
        Keyboard.Focus(InputBox);
    }

    internal void SetPreviewInputText()
    {
        if (_viewModel is null)
        {
            return;
        }
        InputBox.ApplyTemplate();
        SyncInputBox(_viewModel.InputDraft, moveCaretToEnd: true);
        InputBox.UpdateLayout();
        Keyboard.Focus(InputBox);
    }

    private void LanPendingBanner_Click(object sender, RoutedEventArgs e) =>
        NavigateRequested?.Invoke("Lan");

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_synchronizingInput || _viewModel is null)
        {
            return;
        }

        var snapshot = _viewModel.ApplyInputEdit(
            InputOrigin,
            _appliedInputRevision,
            InputBox.Text,
            _imeComposing,
            InputBox.IsKeyboardFocusWithin);
        _appliedInputRevision = snapshot.Revision;
        if (!string.Equals(snapshot.Text, InputBox.Text, StringComparison.Ordinal)
            && !InputBox.IsKeyboardFocusWithin)
        {
            SyncInputBox(snapshot, moveCaretToEnd: false);
        }
    }

    private void InputBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            SyncInputBox(_viewModel.InputDraft, moveCaretToEnd: false);
        }
    }

    private void QthCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not Button { Tag: string candidate })
        {
            return;
        }

        _viewModel.SelectQthCandidate(candidate);
        InputBox.Focus();
    }

    private void CallsignHint_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not Button { Tag: CallsignHintChip chip })
        {
            return;
        }

        _viewModel.ApplyCallsignHint(chip);
        InputBox.Focus();
    }

    private void UndoSuggestion_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.UndoSuggestion();
        InputBox.Focus();
    }

    private void InputBox_TextInputStart(object sender, TextCompositionEventArgs e) =>
        SetImeComposition(true);

    private void InputBox_TextInputUpdate(object sender, TextCompositionEventArgs e) =>
        SetImeComposition(true);

    private void InputBox_TextInput(object sender, TextCompositionEventArgs e) =>
        SetImeComposition(false);

    private void SetImeComposition(bool composing)
    {
        _imeComposing = composing;
        _viewModel?.SetImeCompositionState(InputOrigin, composing);
    }

    private void ViewModel_InputDraftChanged(object? sender, QuickInputDraftChangedEventArgs e)
    {
        // The focused TextBox owns its complete raw string, caret and undo
        // stack.  Never assign Text while it has focus unless this is an
        // explicit operation such as a successful submit clearing the draft.
        // IME metadata and cross-window notifications are deliberately not
        // allowed to replace the complete string between TextChanged events.
        if (InputBox.IsKeyboardFocusWithin && !e.ForceApplyToEditors)
        {
            return;
        }

        SyncInputBox(e.Snapshot, moveCaretToEnd: true);
    }

    private void SyncInputBox(QuickInputDraftSnapshot? snapshot, bool moveCaretToEnd)
    {
        if (snapshot is null)
        {
            return;
        }

        _appliedInputRevision = snapshot.Revision;
        if (string.Equals(InputBox.Text, snapshot.Text, StringComparison.Ordinal))
        {
            if (moveCaretToEnd && !InputBox.IsKeyboardFocusWithin)
            {
                InputBox.CaretIndex = InputBox.Text.Length;
            }
            return;
        }

        _synchronizingInput = true;
        try
        {
            InputBox.Text = snapshot.Text;
            if (moveCaretToEnd)
            {
                InputBox.CaretIndex = InputBox.Text.Length;
            }
        }
        finally
        {
            _synchronizingInput = false;
        }
    }

    private void RecordsGrid_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid)
        {
            CheckinGridEditing.HandleDoubleClick(this, _viewModel, grid, quickGrid: true, e);
        }
    }

    private void RecordsGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is DataGrid grid)
        {
            CheckinGridEditing.HandleKeyDown(this, _viewModel, grid, quickGrid: true, e);
        }
    }

    public void Dispose()
    {
        TextCompositionManager.RemovePreviewTextInputStartHandler(InputBox, InputBox_TextInputStart);
        TextCompositionManager.RemovePreviewTextInputUpdateHandler(InputBox, InputBox_TextInputUpdate);
        TextCompositionManager.RemoveTextInputHandler(InputBox, InputBox_TextInput);
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.InputDraftChanged -= ViewModel_InputDraftChanged;
            _subscribedViewModel = null;
        }
        EmptyGridScrollExtent.Unwire(RecentGrid);
        GC.SuppressFinalize(this);
    }
}
