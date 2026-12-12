using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Geometry;
using XenoAtom.Terminal.UI.Input;
using XenoAtom.Terminal.UI.Styling;

namespace CodeAlta.Tui.Views;

internal sealed class AskQuestionFormView
{
    private const string NextQuestionGlyph = "→";
    private const string LastQuestionGlyph = "✓";

    private readonly AltaAskRequest _request;
    private readonly State<int> _helpVersion = new(0);
    private readonly bool[] _visited;
    private readonly CheckBox[][] _choices;
    private readonly TextBox[] _freeformBoxes;
    private bool _hasFileReviewCommands;

    public AskQuestionFormView(AltaQueuedAsk ask)
    {
        ArgumentNullException.ThrowIfNull(ask);
        _request = ask.Request;
        _visited = new bool[_request.Questions.Count];
        _choices = new CheckBox[_request.Questions.Count][];
        _freeformBoxes = new TextBox[_request.Questions.Count];

        var pages = _request.Questions
            .Select((question, index) => new TabPage(BuildQuestionTabHeader(question, index), BuildQuestionPage(question, index)))
            .ToArray();
        Tabs = new TabControl(pages)
            .Style(TabControlStyle.NoBorder)
            .HorizontalAlignment(Align.Stretch)
            .VerticalAlignment(Align.Stretch);
        Tabs.SelectionChanged((_, e) =>
        {
            SelectedIndex = e.NewIndex;
            FocusSelectedQuestionInput();
        });
        if (Tabs.Tabs.Count > 0)
        {
            Tabs.SelectedIndex = 0;
        }

        InitialFocusTarget = GetQuestionFocusTarget(0) ?? Tabs;
        Root = new DockLayout(
            top: null,
            content: Tabs,
            bottom: BuildBottomBar())
        {
            HorizontalAlignment = Align.Stretch,
            VerticalAlignment = Align.Stretch,
            Margin = new Thickness(1),
        };
        AddNavigationCommands(Root);
        Root.KeyDown((_, e) => HandleKeyDown(e));
    }

    public event EventHandler<IReadOnlyList<AltaAskAnswer>>? Submitted;

    public event EventHandler? CancelRequested;

    public Visual Root { get; }

    public TabControl Tabs { get; }

    public Visual InitialFocusTarget { get; }

    public int SelectedIndex { get; private set; }

    public IReadOnlyList<bool> Visited => _visited;

    public void AddFileReviewCommands(AskFileReviewView fileReview)
    {
        ArgumentNullException.ThrowIfNull(fileReview);
        _hasFileReviewCommands = true;
        _helpVersion.Value++;
        Root.AddCommand(fileReview.CreateSaveCommand());
        Root.AddCommand(fileReview.CreateClearCommentsCommand());
        Root.AddCommand(fileReview.CreateFocusEditorCommand());
        Root.AddCommand(new Command
        {
            Id = "CodeAlta.Ask.FocusQuestions",
            LabelMarkup = SR.T("Focus ask questions"),
            DescriptionMarkup = SR.T("Move focus back to the active ask question."),
            Sequence = new KeySequence(
                new KeyGesture(TerminalChar.CtrlG, TerminalModifiers.Ctrl),
                new KeyGesture(TerminalChar.CtrlN, TerminalModifiers.Ctrl)),
            Presentation = CommandPresentation.None,
            Execute = _ => FocusCurrentQuestionInput(),
        });
    }

    public void FocusCurrentQuestionInput()
        => FocusSelectedQuestionInput();

    public void Next()
    {
        MarkVisited();
        if (_request.Questions.Count == 0)
        {
            return;
        }

        Tabs.SelectedIndex = Math.Min(Tabs.SelectedIndex + 1, _request.Questions.Count - 1);
        SelectedIndex = Tabs.SelectedIndex;
        FocusSelectedQuestionInput();
    }

    public void Previous()
    {
        MarkVisited();
        if (_request.Questions.Count == 0)
        {
            return;
        }

        Tabs.SelectedIndex = Math.Max(Tabs.SelectedIndex - 1, 0);
        SelectedIndex = Tabs.SelectedIndex;
        FocusSelectedQuestionInput();
    }

    public void SubmitOrAdvance()
    {
        MarkVisited();
        var nextUnvisited = Array.FindIndex(_visited, static visited => !visited);
        if (nextUnvisited >= 0)
        {
            Tabs.SelectedIndex = nextUnvisited;
            SelectedIndex = nextUnvisited;
            FocusSelectedQuestionInput();
            return;
        }

        if (CanSubmit())
        {
            Submitted?.Invoke(this, CollectAnswers());
        }
    }

    private Visual BuildQuestionTabHeader(AltaAskQuestion question, int index)
    {
        var title = question.Title ?? SR.T("Question {0}", index + 1);
        var progressGlyph = index + 1 < _request.Questions.Count ? NextQuestionGlyph : LastQuestionGlyph;
        return new TextBlock($"{title} {progressGlyph}");
    }

    private Visual BuildBottomBar()
    {
        return new VStack(
            new Markup(BuildHelpMarkup) { Wrap = true },
            new HStack(
            [
                new Button(new TextBlock(SR.T("Submit")))
                    .Tone(ControlTone.Primary)
                    .IsEnabled(CanSubmit)
                    .Click(SubmitOrAdvance),
                new Button(new TextBlock(SR.T("Cancel")))
                    .Tone(ControlTone.Error)
                    .Click(() => CancelRequested?.Invoke(this, EventArgs.Empty)),
            ])
            {
                Spacing = 1,
                HorizontalAlignment = Align.Start,
            })
        {
            Spacing = 1,
            HorizontalAlignment = Align.Stretch,
        };
    }

    private string BuildHelpMarkup()
    {
        _ = _helpVersion.Value;
        return _hasFileReviewCommands
            ? $"[dim]{SR.T("LEFT/RIGHT questions · UP/DOWN choices · SPACE toggle · ENTER submit · ESC cancel · Ctrl+G Ctrl+E file editor")}[/]"
            : $"[dim]{SR.T("LEFT/RIGHT questions · UP/DOWN choices · SPACE toggle · ENTER submit · ESC cancel")}[/]";
    }

    private Visual BuildQuestionPage(AltaAskQuestion question, int index)
    {
        var children = new List<Visual>
        {
            new TextBlock(question.Question ?? question.Title ?? SR.T("Question {0}", index + 1)) { Wrap = true },
        };
        if (!string.IsNullOrWhiteSpace(question.Description))
        {
            children.Add(CreateDimMarkup(question.Description));
        }

        var choices = _choices[index] = new CheckBox[question.Choices.Count];
        for (var i = 0; i < choices.Length; i++)
        {
            var choice = question.Choices[i];
            var title = new TextBlock($"{i + 1}. {choice.Title}") { Wrap = true };
            Visual label = string.IsNullOrWhiteSpace(choice.Description)
                ? title
                : new VStack(title, CreateDimMarkup(choice.Description)) { Spacing = 0, HorizontalAlignment = Align.Stretch };
            var box = choices[i] = new CheckBox(label) { AutoFocus = i == 0, HorizontalAlignment = Align.Stretch };
            if (!question.AllowMultiSelect)
            {
                box.ValueChanged((_, e) =>
                {
                    if (!e.NewValue) return;
                    foreach (var other in choices)
                    {
                        if (other != box) other.IsChecked = false;
                    }
                });
            }

            var position = i;
            box.KeyDown((_, e) =>
            {
                if (e.Key is TerminalKey.Up or TerminalKey.Down)
                {
                    var next = Math.Clamp(position + (e.Key == TerminalKey.Up ? -1 : 1), 0, choices.Length - 1);
                    box.App?.Focus(choices[next]);
                    e.Handled = true;
                }
            });
            children.Add(box);
        }

        var fieldTitle = question.Freeform?.Title ?? (choices.Length > 0 ? SR.T("Other answer") : null);
        if (!string.IsNullOrWhiteSpace(fieldTitle))
        {
            children.Add(new TextBlock(fieldTitle) { Wrap = true });
        }

        var freeform = new TextBox()
            .Placeholder(question.Freeform?.Placeholder ?? (choices.Length > 0 ? SR.T("Type your own answer…") : string.Empty))
            .HorizontalAlignment(Align.Stretch);
        freeform.AutoFocus = choices.Length == 0;
        _freeformBoxes[index] = freeform;
        children.Add(freeform);

        return new ScrollViewer(new VStack(children.ToArray())
        {
            Spacing = 1,
            Margin = new Thickness(1, 1, 1, 1),
            HorizontalAlignment = Align.Stretch,
            VerticalAlignment = Align.Stretch,
        }, focusable: false)
            .HorizontalScrollEnabled(false)
            .VerticalScrollEnabled(true)
            .Stretch();
    }

    private void AddNavigationCommands(Visual visual)
    {
        visual.AddCommand(new Command { Id = "CodeAlta.Ask.Next", LabelMarkup = SR.T("Next"), DescriptionMarkup = SR.T("Next ask question."), Gesture = new KeyGesture(TerminalChar.CtrlN, TerminalModifiers.Ctrl), Execute = _ => Next() });
        visual.AddCommand(new Command { Id = "CodeAlta.Ask.Previous", LabelMarkup = SR.T("Previous"), DescriptionMarkup = SR.T("Previous ask question."), Gesture = new KeyGesture(TerminalChar.CtrlP, TerminalModifiers.Ctrl), Execute = _ => Previous() });
        visual.AddCommand(new Command { Id = "CodeAlta.Ask.SubmitOrAdvance", LabelMarkup = SR.T("Submit"), DescriptionMarkup = SR.T("Validate/advance or submit ask answers."), Gesture = new KeyGesture(TerminalKey.Enter), Execute = _ => SubmitOrAdvance() });
        visual.AddCommand(new Command { Id = "CodeAlta.Ask.Cancel", LabelMarkup = SR.T("Cancel"), DescriptionMarkup = SR.T("Cancel ask mode."), Gesture = new KeyGesture(TerminalKey.Escape), Execute = _ => CancelRequested?.Invoke(this, EventArgs.Empty) });
    }

    private static Markup CreateDimMarkup(string text)
        => new($"[dim]{AnsiMarkup.Escape(text)}[/]") { Wrap = true };

    private void HandleKeyDown(KeyEventArgs e)
    {
        if (HandleQuestionNavigationKeyDown(e))
        {
            return;
        }

        switch (e.Key)
        {
            case TerminalKey.Up:
            case TerminalKey.Down:
                e.Handled = true;
                break;
            case TerminalKey.Enter:
                SubmitOrAdvance();
                e.Handled = true;
                break;
            case TerminalKey.Escape:
                CancelRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
        }
    }

    private bool HandleQuestionNavigationKeyDown(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case TerminalKey.Right:
                Next();
                e.Handled = true;
                return true;
            case TerminalKey.Left:
                Previous();
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    private Visual? GetQuestionFocusTarget(int questionIndex)
    {
        if ((uint)questionIndex >= (uint)_request.Questions.Count)
        {
            return null;
        }

        var choices = _choices[questionIndex];
        return choices.Length > 0 ? choices.FirstOrDefault(choice => choice.IsChecked) ?? choices[0] : _freeformBoxes[questionIndex];
    }

    private void FocusSelectedQuestionInput()
    {
        if (GetQuestionFocusTarget(SelectedIndex) is { } target)
        {
            target.App?.Focus(target);
        }
    }

    private void MarkVisited()
    {
        if ((uint)SelectedIndex < (uint)_visited.Length)
        {
            _visited[SelectedIndex] = true;
        }
    }

    private bool CanSubmit()
    {
        for (var index = 0; index < _choices.Length; index++)
        {
            if (!_request.Questions[index].IsOptional && _choices[index].Length > 0 && !_choices[index].Any(choice => choice.IsChecked)
                && string.IsNullOrWhiteSpace(_freeformBoxes[index].Text))
            {
                return false;
            }
        }

        return true;
    }

    private IReadOnlyList<AltaAskAnswer> CollectAnswers()
    {
        var answers = new AltaAskAnswer[_request.Questions.Count];
        for (var index = 0; index < _request.Questions.Count; index++)
        {
            answers[index] = new AltaAskAnswer
            {
                QuestionIndex = index,
                SelectedChoiceIndexes = [.. _choices[index].Index().Where(pair => pair.Item.IsChecked).Select(pair => pair.Index)],
                FreeformText = _freeformBoxes[index].Text,
            };
        }

        return answers;
    }
}
