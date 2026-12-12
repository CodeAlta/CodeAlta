using CodeAlta.Tui.App;
using CodeAlta.Catalog;
using CodeAlta.Tui.Models;
using CodeAlta.Orchestration.Runtime.SystemPrompts;
using CodeAlta.Tui.Presentation.Chat;
using CodeAlta.Tui.Presentation.Editing;
using XenoAtom.Ansi;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using CodeAlta.Tui.Presentation.Styling;
using XenoAtom.Terminal.UI.Commands;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Geometry;
using XenoAtom.Terminal.UI.Input;
using XenoAtom.Terminal.UI.Styling;
using XenoAtom.Terminal.UI.Templating;
using XenoAtom.Terminal.UI.Text;
using PromptStorageScope = CodeAlta.Catalog.PromptResourceScope;

namespace CodeAlta.Tui.Views;

internal sealed class PromptManagementDialog
{
    private const string PromptEditorLanguageId = "markdown";
    private const string PromptEditorFileName = "prompt.md";

    private readonly CatalogOptions _catalogOptions;
    private readonly Func<ProjectDescriptor?> _getSelectedProject;
    private readonly Func<Rectangle?> _getBounds;
    private readonly Func<Visual?> _getFocusTarget;
    private readonly Action _onPromptsChanged;
    private readonly Action<string, StatusTone> _setStatus;
    private readonly AgentPromptCatalog _promptCatalog;
    private readonly AgentPromptCatalogQuery _query;
    private readonly PromptResourceStore _promptStore;
    private PromptEditingSession? _editingSession;
    private readonly OptionList<PromptRow> _promptList;
    private readonly OptionList<SystemPromptRow> _systemPromptList;
    private readonly TextBox _nameBox;
    private readonly TextBox _descriptionBox;
    private readonly TextBox _systemBox;
    private readonly CodeEditor _bodyEditor;
    private readonly State<int> _selectionVersion = new(0);
    private readonly State<int> _editVersion = new(0);
    private readonly State<string?> _statusMessage = new(null);
    private Dialog? _dialog;
    private IReadOnlyList<PromptRow> _rows = [];
    private IReadOnlyList<SystemPromptRow> _systemRows = [];
    private PromptRow? _selectedRow;
    private SystemPromptRow? _selectedSystemRow;
    private PromptResourceTab _activeTab = PromptResourceTab.AgentPrompt;
    private bool _loadingSelection;
    private bool _suppressTabSelectionChanged;
    private bool _suppressEditorChanged;
    private string _loadedName = string.Empty;
    private string? _loadedDescription;
    private string _loadedSystem = AgentPromptCatalog.DefaultPromptName;
    private string _loadedBody = string.Empty;
    private PromptCompositionMode _loadedMode = PromptCompositionMode.Replace;

    public PromptManagementDialog(
        CatalogOptions catalogOptions,
        TextFileCodec textFiles,
        Func<ProjectDescriptor?> getSelectedProject,
        Func<Rectangle?> getBounds,
        Func<Visual?> getFocusTarget,
        Action onPromptsChanged,
        Action<string, StatusTone> setStatus,
        AgentPromptCatalog? promptCatalog = null,
        AgentPromptCatalogQuery? query = null)
    {
        ArgumentNullException.ThrowIfNull(catalogOptions);
        ArgumentNullException.ThrowIfNull(getSelectedProject);
        ArgumentNullException.ThrowIfNull(getBounds);
        ArgumentNullException.ThrowIfNull(getFocusTarget);
        ArgumentNullException.ThrowIfNull(onPromptsChanged);
        ArgumentNullException.ThrowIfNull(setStatus);

        _catalogOptions = catalogOptions;
        _getSelectedProject = getSelectedProject;
        _getBounds = getBounds;
        _getFocusTarget = getFocusTarget;
        _onPromptsChanged = onPromptsChanged;
        _setStatus = setStatus;
        _promptCatalog = promptCatalog ?? new AgentPromptCatalog();
        _query = query ?? CreateQuery();
        var roots = _promptCatalog.ResolveRoots(_query);
        _promptStore = new PromptResourceStore(roots.ShippedPromptRoot, roots.GlobalPromptRoot, roots.ProjectPromptRoot, textFiles);

        _promptList = new OptionList<PromptRow>()
            .ActivateOnClick(false)
            .HorizontalAlignment(Align.Stretch)
            .VerticalAlignment(Align.Stretch);
        _promptList.ItemTemplate = new DataTemplate<PromptRow>(
            static (DataTemplateValue<PromptRow> value, in DataTemplateContext _) => BuildPromptRowVisual(value.GetValue()),
            null);
        _promptList.SelectionChanged((_, e) => OnAgentPromptSelectionChanged(e.OldIndex, e.NewIndex));
        _promptList.AddCommand(new Command
        {
            Id = "CodeAlta.Prompts.Delete",
            LabelMarkup = SR.T("Delete Prompt"),
            DescriptionMarkup = SR.T("Delete the selected non-built-in prompt."),
            Gesture = new KeyGesture(TerminalKey.Delete),
            CanExecute = _ => !IsSelectedReadOnly() && _selectedRow is not null,
            Execute = _ => DeleteSelectedPrompt(),
        });

        _systemPromptList = new OptionList<SystemPromptRow>()
            .ActivateOnClick(false)
            .HorizontalAlignment(Align.Stretch)
            .VerticalAlignment(Align.Stretch);
        _systemPromptList.ItemTemplate = new DataTemplate<SystemPromptRow>(
            static (DataTemplateValue<SystemPromptRow> value, in DataTemplateContext _) => BuildSystemPromptRowVisual(value.GetValue()),
            null);
        _systemPromptList.SelectionChanged((_, e) => OnSystemPromptSelectionChanged(e.OldIndex, e.NewIndex));
        _systemPromptList.AddCommand(new Command
        {
            Id = "CodeAlta.SystemPrompts.Delete",
            LabelMarkup = SR.T("Delete System Prompt"),
            DescriptionMarkup = SR.T("Delete the selected non-built-in system prompt."),
            Gesture = new KeyGesture(TerminalKey.Delete),
            CanExecute = _ => !IsSelectedReadOnly() && _selectedSystemRow is not null,
            Execute = _ => DeleteSelectedPrompt(),
        });

        _nameBox = new TextBox()
            .Placeholder(SR.T("Display name"))
            .HorizontalAlignment(Align.Stretch)
            .IsEnabled(() => _activeTab == PromptResourceTab.AgentPrompt && !IsSelectedReadOnly());
        _descriptionBox = new TextBox()
            .Placeholder(SR.T("Optional description"))
            .HorizontalAlignment(Align.Stretch)
            .IsEnabled(() => _activeTab == PromptResourceTab.AgentPrompt && !IsSelectedReadOnly());
        _systemBox = new TextBox()
            .Placeholder(AgentPromptCatalog.DefaultPromptName)
            .HorizontalAlignment(Align.Stretch)
            .IsEnabled(() => _activeTab == PromptResourceTab.AgentPrompt && !IsSelectedReadOnly());
        _nameBox.TextDocument.Changed += OnEditorChanged;
        _descriptionBox.TextDocument.Changed += OnEditorChanged;
        _systemBox.TextDocument.Changed += OnEditorChanged;

        _bodyEditor = CreateMarkdownEditor(string.Empty)
            .IsEnabled(() => !IsSelectedReadOnly());
        SetBodyText(string.Empty);
    }

    public void Show()
    {
        if (_dialog is not null)
        {
            _dialog.App?.Focus(_promptList);
            return;
        }

        _dialog = BuildDialog();
        ResponsiveDialogSize.Apply(_dialog, _getBounds(), minWidth: 108, minHeight: 26, widthFactor: 0.88, heightFactor: 0.78);
        _dialog.Show();
        ReloadPrompts(selectPath: null);
        _dialog.App?.Focus(_promptList);
    }

    private Dialog BuildDialog()
    {
        var closeButton = new Button(new TextBlock($"{TerminalIcons.MdClose} {SR.T("Close")}"))
        {
            HorizontalAlignment = Align.End,
            VerticalAlignment = Align.Start,
        };
        closeButton.Click(RequestClose);

        var newGlobalButton = new Button(SR.T("New global"))
            .Tone(ControlTone.Primary)
            .Click(() => ShowNewPromptDialog(PromptStorageScope.Global));
        var newProjectButton = new Button(SR.T("New project"))
            .Tone(ControlTone.Primary)
            .IsEnabled(() => _query.ProjectRoot is not null)
            .Click(() => ShowNewPromptDialog(PromptStorageScope.Project));
        var saveButton = new Button($"{TerminalIcons.MdContentSaveCheckOutline} {SR.T("Save")}")
            .Tone(ControlTone.Success)
            .IsEnabled(CanSaveSelectedPrompt)
            .Click(SaveSelectedPrompt);
        var deleteButton = new Button($"{TerminalIcons.MdTrashCanOutline} {SR.T("Delete")}")
            .Tone(ControlTone.Error)
            .IsEnabled(() => !IsSelectedReadOnly() && GetSelectedPath() is not null)
            .Click(DeleteSelectedPrompt);
        var refreshButton = new Button(SR.T("Refresh"))
            .Click(RefreshPrompts);

        var toolbar = new HStack(newGlobalButton, newProjectButton, saveButton, deleteButton, refreshButton)
        {
            Spacing = 1,
            HorizontalAlignment = Align.Stretch,
        };

        var intro = new Markup($"[dim]{SR.T("Agent prompts are Markdown files under built-in content, ~/.alta/prompts/agents, or project .alta/prompts/agents. Later sources override earlier ids; built-ins are read-only. Use the System Prompt tab to edit only global/project system prompt overrides.")}[/]")
        {
            Wrap = true,
        };

        var leftPane = new VStack(
            new TextBlock(SR.T("Agent Prompts")),
            new Border(new ScrollViewer(_promptList, focusable: false).Stretch())
                .Style(BorderStyle.Rounded)
                .Padding(new Thickness(1, 0, 1, 0))
                .HorizontalAlignment(Align.Stretch)
                .VerticalAlignment(Align.Stretch))
        {
            Spacing = 0,
            HorizontalAlignment = Align.Stretch,
            VerticalAlignment = Align.Stretch,
        };

        var systemLeftPane = new VStack(
            new TextBlock(SR.T("System Prompts")),
            new Border(new ScrollViewer(_systemPromptList, focusable: false).Stretch())
                .Style(BorderStyle.Rounded)
                .Padding(new Thickness(1, 0, 1, 0))
                .HorizontalAlignment(Align.Stretch)
                .VerticalAlignment(Align.Stretch))
        {
            Spacing = 0,
            HorizontalAlignment = Align.Stretch,
            VerticalAlignment = Align.Stretch,
        };

        var form = new Grid
            {
                HorizontalAlignment = Align.Stretch,
            }
            .Rows(
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto })
            .Columns(
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Star(1) });
        form.Cell(new TextBlock(SR.T("Name")) { VerticalAlignment = Align.Center }, 0, 0);
        form.Cell(_nameBox.Stretch(), 0, 1);
        form.Cell(new TextBlock(SR.T("Description")) { VerticalAlignment = Align.Center }, 1, 0);
        form.Cell(_descriptionBox.Stretch(), 1, 1);
        form.Cell(new TextBlock(SR.T("System")) { VerticalAlignment = Align.Center }, 2, 0);
        form.Cell(_systemBox.Stretch(), 2, 1);

        var sourceSummary = new Markup(BuildSelectionSummaryMarkup)
        {
            Wrap = true,
            HorizontalAlignment = Align.Stretch,
        };
        var status = new Markup(BuildStatusMarkup)
        {
            Wrap = true,
            HorizontalAlignment = Align.Stretch,
        };
        var editorFrame = new Border(
            new ScrollViewer(_bodyEditor.Stretch(), focusable: false)
                .HorizontalAlignment(Align.Stretch)
                .VerticalAlignment(Align.Stretch))
        {
            HorizontalAlignment = Align.Stretch,
            VerticalAlignment = Align.Stretch,
        };

        var rightPane = new Grid
            {
                HorizontalAlignment = Align.Stretch,
                VerticalAlignment = Align.Stretch,
            }
            .Rows(
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Star(1) },
                new RowDefinition { Height = GridLength.Auto })
            .Columns(new ColumnDefinition { Width = GridLength.Star(1) });
        rightPane.Cell(form, 0, 0);
        rightPane.Cell(sourceSummary, 1, 0);
        rightPane.Cell(new TextBlock(SR.T("Markdown body")), 2, 0);
        rightPane.Cell(editorFrame, 3, 0);
        rightPane.Cell(status, 4, 0);

        var tabs = new TabControl(
            new TabPage(SR.T("Agent Prompt"), leftPane),
            new TabPage(SR.T("System Prompt"), systemLeftPane));
        tabs.SelectionChanged((sender, e) =>
        {
            if (sender is TabControl tabControl)
            {
                OnResourceTabSelectionChanged(tabControl, e.OldIndex, e.NewIndex);
            }
        });

        var splitter = new HSplitter(tabs, rightPane)
        {
            Ratio = 0.34,
            MinFirst = 34,
            MinSecond = 60,
        };

        var content = new DockLayout()
            .Top(new VStack(toolbar, intro)
            {
                Spacing = 1,
                HorizontalAlignment = Align.Stretch,
            })
            .Content(splitter)
            .HorizontalAlignment(Align.Stretch)
            .VerticalAlignment(Align.Stretch);

        var dialog = new Dialog()
            .Title(SR.T("Agent Prompts"))
            .TopRightText(closeButton)
            .BottomLeftText(new Markup($"[dim]{SR.T("Ctrl+S Save · Ctrl+N New global · Ctrl+P New project · Delete Remove · Esc Close")}[/]"))
            .IsModal(true)
            .Padding(1)
            .Content(content);
        dialog.AddCommand(new Command
        {
            Id = "CodeAlta.Prompts.Save",
            LabelMarkup = SR.T("Save"),
            DescriptionMarkup = SR.T("Save the selected prompt."),
            Gesture = new KeyGesture(TerminalChar.CtrlS, TerminalModifiers.Ctrl),
            Presentation = CommandPresentation.CommandBar,
            Importance = CommandImportance.Primary,
            CanExecute = _ => CanSaveSelectedPrompt(),
            Execute = _ => SaveSelectedPrompt(),
        });
        dialog.AddCommand(new Command
        {
            Id = "CodeAlta.Prompts.NewGlobal",
            LabelMarkup = SR.T("New Global Prompt"),
            DescriptionMarkup = SR.T("Create a user-global prompt override."),
            Gesture = new KeyGesture(TerminalChar.CtrlN, TerminalModifiers.Ctrl),
            Execute = _ => ShowNewPromptDialog(PromptStorageScope.Global),
        });
        dialog.AddCommand(new Command
        {
            Id = "CodeAlta.Prompts.NewProject",
            LabelMarkup = SR.T("New Project Prompt"),
            DescriptionMarkup = SR.T("Create a project-local prompt override."),
            Gesture = new KeyGesture(TerminalChar.CtrlP, TerminalModifiers.Ctrl),
            CanExecute = _ => _getSelectedProject() is not null,
            Execute = _ => ShowNewPromptDialog(PromptStorageScope.Project),
        });
        dialog.AddCommand(new Command
        {
            Id = "CodeAlta.Prompts.Close",
            LabelMarkup = SR.T("Close"),
            DescriptionMarkup = SR.T("Close the prompt manager."),
            Gesture = new KeyGesture(TerminalKey.Escape),
            Importance = CommandImportance.Primary,
            Execute = _ => RequestClose(),
        });
        return dialog;
    }

    private void ReloadPrompts(string? selectPath)
    {
        ReloadAgentPrompts(selectPath);
        ReloadSystemPrompts(selectPath: null);
    }

    private void ReloadActivePrompts(string? selectPath)
    {
        if (_activeTab == PromptResourceTab.SystemPrompt)
        {
            ReloadSystemPrompts(selectPath);
        }
        else
        {
            ReloadAgentPrompts(selectPath);
        }
    }

    private void RefreshPrompts()
    {
        if (!HasUnsavedChanges()) { ReloadActivePrompts(GetSelectedPath()); return; }
        new ConfirmationDialog(SR.T("Discard Prompt Changes?"),
            [SR.T("The selected prompt has unsaved changes.")], SR.T("Discard"), ControlTone.Error,
            () => { ReloadActivePrompts(GetSelectedPath()); return Task.CompletedTask; }, _getBounds, () => _bodyEditor).Show();
    }

    private PromptFileContent LoadEditingSnapshot(AgentPromptSourceKind source, PromptResourceKind kind, string path)
    {
        var scope = source switch
        {
            AgentPromptSourceKind.BuiltIn => PromptResourceScope.BuiltIn,
            AgentPromptSourceKind.UserGlobal => PromptResourceScope.Global,
            AgentPromptSourceKind.Project => PromptResourceScope.Project,
            _ => throw new ArgumentException("Unknown prompt source."),
        };
        var snapshot = _promptStore.Load(_promptStore.Identify(scope, kind, path));
        _editingSession = new PromptEditingSession(_promptStore, snapshot);
        return snapshot.Content;
    }

    private void ClearFailedSelection(Exception error)
    {
        _editingSession = null;
        _loadedName = _loadedSystem = _loadedBody = string.Empty;
        _loadedDescription = null;
        _nameBox.Text = _descriptionBox.Text = _systemBox.Text = string.Empty;
        SetBodyText(string.Empty);
        SetDialogStatus(SR.T("Failed to load prompt: {0}", error.Message), StatusTone.Error);
    }

    private void ReloadAgentPrompts(string? selectPath)
    {
        var prompts = _promptCatalog.ListPrompts(_query);
        _rows = prompts
            // The files of CodeAlta: an agent of GitHub Copilot or Claude Code is not edited here.
            .Where(static prompt => !prompt.IsExternal)
            .OrderBy(static prompt => prompt.Precedence)
            .ThenBy(static prompt => prompt.PromptName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static prompt => prompt.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Select(static prompt => new PromptRow(prompt))
            .ToArray();

        _loadingSelection = true;
        try
        {
            _promptList.Items.Clear();
            foreach (var row in _rows)
            {
                _promptList.Items.Add(row);
            }

            var selectedIndex = FindPromptIndex(selectPath);
            _promptList.SelectedIndex = selectedIndex;
            LoadSelectedAgentPrompt(selectedIndex);
        }
        finally
        {
            _loadingSelection = false;
        }
    }

    private void ReloadSystemPrompts(string? selectPath)
    {
        var prompts = _promptCatalog.ListSystemPrompts(_query);
        _systemRows = prompts
            .OrderBy(static prompt => prompt.Precedence)
            .ThenBy(static prompt => prompt.PromptName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static prompt => prompt.SourcePath, StringComparer.OrdinalIgnoreCase)
            .Select(static prompt => new SystemPromptRow(prompt))
            .ToArray();

        _loadingSelection = true;
        try
        {
            _systemPromptList.Items.Clear();
            foreach (var row in _systemRows)
            {
                _systemPromptList.Items.Add(row);
            }

            var selectedIndex = FindSystemPromptIndex(selectPath);
            _systemPromptList.SelectedIndex = selectedIndex;
            if (_activeTab == PromptResourceTab.SystemPrompt)
            {
                LoadSelectedSystemPrompt(selectedIndex);
            }
        }
        finally
        {
            _loadingSelection = false;
        }
    }

    private AgentPromptCatalogQuery CreateQuery()
    {
        var project = _getSelectedProject();
        return new AgentPromptCatalogQuery
        {
            UserProfileRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            OtherTools = new CodeAltaConfigStore(_catalogOptions).LoadOtherTools(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            UserCodeAltaRoot = _catalogOptions.GlobalRoot,
            ProjectRoot = project?.ProjectPath,
            ProjectPromptResourcesTrusted = project is not null,
        };
    }

    private int FindPromptIndex(string? sourcePath)
    {
        if (_rows.Count == 0)
        {
            return -1;
        }

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            var index = _rows.ToList().FindIndex(row => string.Equals(row.Descriptor.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                return index;
            }
        }

        var defaultIndex = _rows.ToList().FindLastIndex(static row =>
            !row.Descriptor.IsShadowed &&
            string.Equals(row.Descriptor.PromptName, AgentPromptCatalog.DefaultPromptName, StringComparison.OrdinalIgnoreCase));
        return defaultIndex >= 0 ? defaultIndex : 0;
    }

    private int FindSystemPromptIndex(string? sourcePath)
    {
        if (_systemRows.Count == 0)
        {
            return -1;
        }

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            var index = _systemRows.ToList().FindIndex(row => string.Equals(row.Descriptor.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                return index;
            }
        }

        var defaultIndex = _systemRows.ToList().FindLastIndex(static row =>
            !row.Descriptor.IsShadowed &&
            string.Equals(row.Descriptor.PromptName, AgentPromptCatalog.DefaultPromptName, StringComparison.OrdinalIgnoreCase));
        return defaultIndex >= 0 ? defaultIndex : 0;
    }

    private void OnAgentPromptSelectionChanged(int oldIndex, int newIndex)
    {
        if (_loadingSelection)
        {
            return;
        }

        if (HasUnsavedChanges())
        {
            _loadingSelection = true;
            try
            {
                _promptList.SelectedIndex = oldIndex;
            }
            finally
            {
                _loadingSelection = false;
            }

            new ConfirmationDialog(
                SR.T("Discard Prompt Changes?"),
                [SR.T("The selected prompt has unsaved changes."), SR.T("Discard those changes and switch to the other prompt?")],
                SR.T("Discard"),
                ControlTone.Error,
                () =>
                {
                    _loadingSelection = true;
                    try
                    {
                        _promptList.SelectedIndex = newIndex;
                        LoadSelectedAgentPrompt(newIndex);
                    }
                    finally
                    {
                        _loadingSelection = false;
                    }

                    return Task.CompletedTask;
                },
                _getBounds,
                () => _bodyEditor)
                .Show();
            return;
        }

        LoadSelectedAgentPrompt(newIndex);
    }

    private void OnSystemPromptSelectionChanged(int oldIndex, int newIndex)
    {
        if (_loadingSelection || _activeTab != PromptResourceTab.SystemPrompt)
        {
            return;
        }

        if (HasUnsavedChanges())
        {
            _loadingSelection = true;
            try
            {
                _systemPromptList.SelectedIndex = oldIndex;
            }
            finally
            {
                _loadingSelection = false;
            }

            new ConfirmationDialog(
                SR.T("Discard Prompt Changes?"),
                [SR.T("The selected system prompt has unsaved changes."), SR.T("Discard those changes and switch to the other system prompt?")],
                SR.T("Discard"),
                ControlTone.Error,
                () =>
                {
                    _loadingSelection = true;
                    try
                    {
                        _systemPromptList.SelectedIndex = newIndex;
                        LoadSelectedSystemPrompt(newIndex);
                    }
                    finally
                    {
                        _loadingSelection = false;
                    }

                    return Task.CompletedTask;
                },
                _getBounds,
                () => _bodyEditor)
                .Show();
            return;
        }

        LoadSelectedSystemPrompt(newIndex);
    }

    private void OnResourceTabSelectionChanged(TabControl tabControl, int oldIndex, int newIndex)
    {
        if (_suppressTabSelectionChanged)
        {
            return;
        }

        var nextTab = newIndex == (int)PromptResourceTab.SystemPrompt
            ? PromptResourceTab.SystemPrompt
            : PromptResourceTab.AgentPrompt;
        if (_activeTab == nextTab)
        {
            return;
        }

        if (HasUnsavedChanges())
        {
            _suppressTabSelectionChanged = true;
            try
            {
                tabControl.SelectedIndex = oldIndex;
            }
            finally
            {
                _suppressTabSelectionChanged = false;
            }

            _dialog?.App?.Focus(_bodyEditor);
            new ConfirmationDialog(
                SR.T("Discard Prompt Changes?"),
                [SR.T("The selected prompt has unsaved changes."), SR.T("Discard those changes and switch tabs?")],
                SR.T("Discard"),
                ControlTone.Error,
                () =>
                {
                    _suppressTabSelectionChanged = true;
                    try
                    {
                        tabControl.SelectedIndex = newIndex;
                        _activeTab = nextTab;
                        LoadSelectedAgentPromptForActiveTab();
                    }
                    finally
                    {
                        _suppressTabSelectionChanged = false;
                    }

                    return Task.CompletedTask;
                },
                _getBounds,
                () => _bodyEditor)
                .Show();
            return;
        }

        _activeTab = nextTab;
        LoadSelectedAgentPromptForActiveTab();
    }

    private void LoadSelectedAgentPromptForActiveTab()
    {
        if (_activeTab == PromptResourceTab.SystemPrompt)
        {
            LoadSelectedSystemPrompt(_systemPromptList.SelectedIndex);
            _dialog?.App?.Focus(_systemPromptList);
        }
        else
        {
            LoadSelectedAgentPrompt(_promptList.SelectedIndex);
            _dialog?.App?.Focus(_promptList);
        }
    }

    private void LoadSelectedAgentPrompt(int index)
    {
        _selectedRow = (uint)index < (uint)_rows.Count ? _rows[index] : null;
        _editingSession = null;
        _suppressEditorChanged = true;
        try
        {
            if (_selectedRow is null)
            {
                _loadedName = string.Empty;
                _loadedDescription = null;
                _loadedSystem = AgentPromptCatalog.DefaultPromptName;
                _loadedBody = string.Empty;
                _loadedMode = PromptCompositionMode.Replace;
                _nameBox.Text = string.Empty;
                _descriptionBox.Text = string.Empty;
                _systemBox.Text = AgentPromptCatalog.DefaultPromptName;
                SetBodyText(string.Empty);
                _statusMessage.Value = SR.T("No prompts were discovered.");
                return;
            }

            var descriptor = _selectedRow.Descriptor;
            var content = LoadEditingSnapshot(descriptor.SourceKind, PromptResourceKind.Agent, descriptor.SourcePath);
            _loadedName = content.Name ?? string.Empty;
            _loadedDescription = content.Description;
            _loadedSystem = content.SystemPromptName ?? string.Empty;
            _loadedBody = content.Body;
            _loadedMode = content.Append ? PromptCompositionMode.Append : PromptCompositionMode.Replace;
            _nameBox.Text = _loadedName;
            _descriptionBox.Text = _loadedDescription ?? string.Empty;
            _systemBox.Text = _loadedSystem;
            SetBodyText(_loadedBody);
            _statusMessage.Value = descriptor.IsBuiltIn
                ? SR.T("Built-in prompts are read-only. Create a global or project prompt with the same file id to override one.")
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ClearFailedSelection(ex);
        }
        finally
        {
            _suppressEditorChanged = false;
            _selectionVersion.Value++;
            _editVersion.Value++;
        }
    }

    private void LoadSelectedSystemPrompt(int index)
    {
        _selectedSystemRow = (uint)index < (uint)_systemRows.Count ? _systemRows[index] : null;
        _editingSession = null;
        _suppressEditorChanged = true;
        try
        {
            _loadedDescription = null;
            _loadedSystem = AgentPromptCatalog.DefaultPromptName;
            _loadedMode = PromptCompositionMode.Replace;
            if (_selectedSystemRow is null)
            {
                _loadedName = string.Empty;
                _loadedBody = string.Empty;
                _nameBox.Text = string.Empty;
                _descriptionBox.Text = string.Empty;
                _systemBox.Text = string.Empty;
                SetBodyText(string.Empty);
                _statusMessage.Value = SR.T("No system prompts were discovered.");
                return;
            }

            var descriptor = _selectedSystemRow.Descriptor;
            var content = LoadEditingSnapshot(descriptor.SourceKind, PromptResourceKind.System, descriptor.SourcePath);
            _loadedName = descriptor.PromptName;
            _loadedBody = content.Body;
            _loadedMode = content.Append ? PromptCompositionMode.Append : PromptCompositionMode.Replace;
            _nameBox.Text = descriptor.PromptName;
            _descriptionBox.Text = string.Empty;
            _systemBox.Text = string.Empty;
            SetBodyText(_loadedBody);
            _statusMessage.Value = descriptor.IsBuiltIn
                ? SR.T("Built-in system prompts are read-only. Create a global or project system prompt with the same file id to override one.")
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ClearFailedSelection(ex);
        }
        finally
        {
            _suppressEditorChanged = false;
            _selectionVersion.Value++;
            _editVersion.Value++;
        }
    }

    private bool IsSelectedReadOnly()
    {
        _ = _selectionVersion.Value;
        if (_editingSession is null) return true;
        return _activeTab == PromptResourceTab.SystemPrompt
            ? _selectedSystemRow?.Descriptor.IsBuiltIn != false
            : _selectedRow?.Descriptor.IsBuiltIn != false;
    }

    private bool CanSaveSelectedPrompt()
        => !IsSelectedReadOnly() && HasUnsavedChanges() && ValidateEditor(out _, out _);

    private bool HasUnsavedChanges()
    {
        _ = _editVersion.Value;
        if (_activeTab == PromptResourceTab.SystemPrompt)
        {
            if (_selectedSystemRow is null || _selectedSystemRow.Descriptor.IsBuiltIn)
            {
                return false;
            }

            return !string.Equals(GetEditorText(_bodyEditor).Trim(), _loadedBody, StringComparison.Ordinal);
        }

        if (_selectedRow is null || _selectedRow.Descriptor.IsBuiltIn)
        {
            return false;
        }

        return !string.Equals(NormalizeOptionalText(_nameBox.Text), NormalizeOptionalText(_loadedName), StringComparison.Ordinal) ||
               !string.Equals(NormalizeOptionalText(_descriptionBox.Text), NormalizeOptionalText(_loadedDescription), StringComparison.Ordinal) ||
               !string.Equals(NormalizeOptionalText(_systemBox.Text), NormalizeOptionalText(_loadedSystem), StringComparison.Ordinal) ||
               !string.Equals(GetEditorText(_bodyEditor).Trim(), _loadedBody, StringComparison.Ordinal);
    }

    private void SaveSelectedPrompt()
    {
        if (_editingSession is not { } editing || IsSelectedReadOnly())
        {
            SetDialogStatus(SR.T("Built-in prompts are read-only."), StatusTone.Warning);
            return;
        }

        if (!ValidateEditor(out var validationMessage, out var values))
        {
            SetDialogStatus(validationMessage, StatusTone.Error);
            return;
        }

        SaveEditingPrompt(editing, values, confirmedRevision: null);
    }

    private void SaveEditingPrompt(PromptEditingSession editing, PromptFileContent values, TextFileRevision? confirmedRevision)
    {
        if (!ReferenceEquals(editing, _editingSession)) return;
        var saved = editing.Save(values, () =>
        {
            SetDialogStatus(SR.T("Saved prompt '{0}'.", editing.Snapshot.Identity.Id), StatusTone.Ready);
            _setStatus(SR.T("Saved prompt '{0}'.", editing.Snapshot.Identity.Id), StatusTone.Ready);
            _onPromptsChanged();
            ReloadActivePrompts(_promptStore.GetPath(editing.Snapshot.Identity));
        }, message => SetDialogStatus(SR.T("Failed to save prompt: {0}", message), StatusTone.Error), confirmedRevision);
        if (!saved && editing.ConflictRevision is { } observed)
        {
            ConfirmConflict(() => SaveEditingPrompt(editing, values, observed));
        }
    }

    private void DeleteSelectedPrompt()
    {
        if (_editingSession is not { } editing || IsSelectedReadOnly())
        {
            SetDialogStatus(SR.T("Built-in prompts are read-only and cannot be deleted."), StatusTone.Warning);
            return;
        }

        new ConfirmationDialog(
            SR.T("Delete Prompt?"),
            [SR.T("Delete '{0}' from {1}?", editing.Snapshot.Identity.Id, _promptStore.GetPath(editing.Snapshot.Identity)), SR.T("This removes only the selected global/project prompt file.")],
            SR.T("Delete"),
            ControlTone.Error,
            () =>
            {
                DeleteEditingPrompt(editing, confirmedRevision: null);
                return Task.CompletedTask;
            },
            _getBounds,
            () => _promptList)
            .Show();
    }

    private void DeleteEditingPrompt(PromptEditingSession editing, TextFileRevision? confirmedRevision)
    {
        if (!ReferenceEquals(editing, _editingSession)) return;
        var deleted = editing.Delete(() =>
        {
            SetDialogStatus(SR.T("Deleted prompt '{0}'.", editing.Snapshot.Identity.Id), StatusTone.Ready);
            _setStatus(SR.T("Deleted prompt '{0}'.", editing.Snapshot.Identity.Id), StatusTone.Ready);
            _onPromptsChanged();
            ReloadActivePrompts(selectPath: null);
        }, message => SetDialogStatus(SR.T("Failed to delete prompt: {0}", message), StatusTone.Error), confirmedRevision);
        if (!deleted && editing.ConflictRevision is { } observed)
            ConfirmConflict(() => DeleteEditingPrompt(editing, observed));
    }

    private void ConfirmConflict(Action retry)
        => new ConfirmationDialog(
            SR.T("Prompt File Changed"),
            [SR.T("The prompt file changed outside this dialog. Your edits have been retained."), SR.T("Apply this operation to the observed version anyway? Further changes will cause another conflict.")],
            SR.T("Continue"), ControlTone.Error,
            () => { retry(); return Task.CompletedTask; }, _getBounds, () => _bodyEditor).Show();

    private void ShowNewPromptDialog(PromptStorageScope scope)
    {
        var resourceTab = _activeTab;
        if (scope == PromptStorageScope.Project && _query.ProjectRoot is null)
        {
            SetDialogStatus(SR.T("Select a project before creating a project {0}.", ResourceLabel(resourceTab)), StatusTone.Warning);
            return;
        }

        var idBox = new TextBox().Placeholder(resourceTab == PromptResourceTab.SystemPrompt ? "system-prompt-id" : "prompt-id").HorizontalAlignment(Align.Stretch);
        var nameBox = new TextBox().Placeholder(SR.T("Display name")).HorizontalAlignment(Align.Stretch);
        var descriptionBox = new TextBox().Placeholder(SR.T("Optional description")).HorizontalAlignment(Align.Stretch);
        var systemBox = new TextBox(AgentPromptCatalog.DefaultPromptName).Placeholder(AgentPromptCatalog.DefaultPromptName).HorizontalAlignment(Align.Stretch);
        TextBlock? validationText = null;
        validationText = new TextBlock(string.Empty)
        {
            Wrap = true,
        }.Style(() => TextBlockStyle.Default with { Foreground = validationText!.GetTheme().Error ?? validationText!.GetTheme().Foreground ?? Color.Default });

        var targetDirectory = ResolveResourceDirectory(scope, resourceTab);
        var form = new Grid
            {
                HorizontalAlignment = Align.Stretch,
            }
            .Rows(
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto },
                new RowDefinition { Height = GridLength.Auto })
            .Columns(
                new ColumnDefinition { Width = GridLength.Auto },
                new ColumnDefinition { Width = GridLength.Star(1) });
        form.Cell(new TextBlock(SR.T("File id")), 0, 0);
        form.Cell(idBox, 0, 1);
        if (resourceTab == PromptResourceTab.AgentPrompt)
        {
            form.Cell(new TextBlock(SR.T("Name")), 1, 0);
            form.Cell(nameBox, 1, 1);
            form.Cell(new TextBlock(SR.T("Description")), 2, 0);
            form.Cell(descriptionBox, 2, 1);
            form.Cell(new TextBlock(SR.T("System")), 3, 0);
            form.Cell(systemBox, 3, 1);
        }

        form.Cell(validationText, 4, 0, columnSpan: 2);

        Dialog? createDialog = null;
        var createButton = new Button(SR.T("Create"))
            .Tone(ControlTone.Success)
            .Click(() => CreatePromptFromDialog(createDialog, scope, resourceTab, idBox, nameBox, descriptionBox, systemBox, validationText));
        var cancelButton = new Button(SR.T("Cancel")).Click(() => createDialog?.Close());
        var content = new VStack(
            new Markup($"[dim]{SR.T("Create a {0} {1} in {2}. The file id becomes <id>{3}; use the same id as a built-in/global prompt to override it.", ScopeLabel(scope), ResourceLabel(resourceTab), AnsiMarkup.Escape(targetDirectory), ResourceSuffix(resourceTab))}[/]") { Wrap = true },
            form,
            new HStack(cancelButton, createButton)
            {
                HorizontalAlignment = Align.End,
                Spacing = 2,
            })
        {
            Spacing = 1,
            HorizontalAlignment = Align.Stretch,
            VerticalAlignment = Align.Stretch,
        };

        createDialog = new Dialog()
            .Title(SR.T("New {0} {1}", ScopeTitle(scope), ResourceTitle(resourceTab)))
            .BottomRightText(new Markup($"[dim]{SR.T("Esc Cancel")}[/]"))
            .IsModal(true)
            .Padding(1)
            .Content(content);
        ResponsiveDialogSize.Apply(createDialog, _getBounds(), minWidth: 74, minHeight: 15, widthFactor: 0.50, heightFactor: 0.36);
        createDialog.AddCommand(new Command
        {
            Id = "CodeAlta.Prompts.New.Close",
            LabelMarkup = SR.T("Cancel"),
            DescriptionMarkup = SR.T("Close the new prompt dialog."),
            Gesture = new KeyGesture(TerminalKey.Escape),
            Importance = CommandImportance.Primary,
            Execute = _ => createDialog.Close(),
        });
        createDialog.Show();
        createDialog.App?.Focus(idBox);
    }

    private void CreatePromptFromDialog(
        Dialog? createDialog,
        PromptStorageScope scope,
        PromptResourceTab resourceTab,
        TextBox idBox,
        TextBox nameBox,
        TextBox descriptionBox,
        TextBox systemBox,
        TextBlock validationText)
    {
        if (createDialog is null)
        {
            return;
        }

        var promptId = NormalizePromptId(idBox.Text, resourceTab);
        if (promptId is null)
        {
            validationText.Text = SR.T("Enter a file id containing only letters, digits, '.', '_', or '-'.");
            return;
        }

        var name = resourceTab == PromptResourceTab.AgentPrompt ? NormalizeRequiredText(nameBox.Text) : promptId;
        if (resourceTab == PromptResourceTab.AgentPrompt && name is null)
        {
            validationText.Text = SR.T("Enter the required prompt display name.");
            return;
        }

        var identity = new PromptResourceIdentity(scope, ResourceKind(resourceTab), promptId);
        var path = _promptStore.GetPath(identity);

        var body = resourceTab == PromptResourceTab.SystemPrompt
            ? SR.T("Describe the base system instructions CodeAlta should use for sessions that select this system prompt.")
            : SR.T("Describe how CodeAlta should handle sessions that use this prompt.");
        var values = new PromptFileContent(
            name!,
            NormalizeOptionalText(descriptionBox.Text),
            NormalizeSystemName(systemBox.Text),
            body,
            false);
        try
        {
            var result = _promptStore.Create(identity, values);
            if (result.IsConflict)
            {
                validationText.Text = SR.T("A prompt file already exists at {0}.", path);
                return;
            }
            createDialog.Close();
            SetDialogStatus(SR.T("Created {0} '{1}'.", ResourceLabel(resourceTab), name), StatusTone.Ready);
            _setStatus(SR.T("Created {0} '{1}'.", ResourceLabel(resourceTab), name), StatusTone.Ready);
            _onPromptsChanged();
            ReloadActivePrompts(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            validationText.Text = SR.T("Failed to create prompt: {0}", ex.Message);
        }
    }

    private string ResolveResourceDirectory(PromptStorageScope scope, PromptResourceTab resourceTab)
        => _promptStore.GetDirectory(scope, ResourceKind(resourceTab));

    private bool ValidateEditor(out string validationMessage, out PromptFileContent values)
    {
        values = null!;
        if (_activeTab == PromptResourceTab.SystemPrompt)
        {
            var systemBody = GetEditorText(_bodyEditor).Trim();
            if (string.IsNullOrWhiteSpace(systemBody))
            {
                validationMessage = SR.T("System prompt body is required.");
                return false;
            }

            values = new PromptFileContent(null, null, null, systemBody, _loadedMode == PromptCompositionMode.Append);
            validationMessage = string.Empty;
            return true;
        }

        var name = NormalizeRequiredText(_nameBox.Text);
        if (name is null && _loadedMode != PromptCompositionMode.Append)
        {
            validationMessage = SR.T("Prompt name is required.");
            return false;
        }

        var body = GetEditorText(_bodyEditor).Trim();
        if (string.IsNullOrWhiteSpace(body))
        {
            validationMessage = SR.T("Prompt body is required.");
            return false;
        }

        // What the editor does not show stays as the file has it: the tools it turns off and the prompts it inherits.
        var loaded = _editingSession?.Snapshot.Content;
        values = new PromptFileContent(
            name,
            NormalizeOptionalText(_descriptionBox.Text),
            NormalizeOptionalText(_systemBox.Text),
            body,
            _loadedMode == PromptCompositionMode.Append)
        {
            IsAbstract = loaded?.IsAbstract,
            Targets = loaded?.Targets,
            Skills = loaded?.Skills ?? [],
            SkillsEnabled = loaded?.SkillsEnabled,
            DisabledTools = loaded?.DisabledTools ?? [],
            Inherits = loaded?.Inherits ?? [],
        };
        try { PromptFileFormat.Validate(PromptResourceKind.Agent, values); }
        catch (ArgumentException ex) { validationMessage = ex.Message; return false; }
        validationMessage = string.Empty;
        return true;
    }

    private string BuildSelectionSummaryMarkup()
    {
        _ = _selectionVersion.Value;
        if (_activeTab == PromptResourceTab.SystemPrompt)
        {
            if (_selectedSystemRow is not { } systemRow)
            {
                return $"[dim]{SR.T("No system prompt selected.")}[/]";
            }

            var systemDescriptor = systemRow.Descriptor;
            var systemReadOnly = systemDescriptor.IsBuiltIn ? $" [warning]{SR.T("read-only")}[/]" : string.Empty;
            var systemShadowed = systemDescriptor.IsShadowed && systemDescriptor.ShadowedByPath is not null
                ? $" [warning]{SR.T("shadowed by {0}", AnsiMarkup.Escape(systemDescriptor.ShadowedByPath))}[/]"
                : string.Empty;
            return $"[dim]{SR.T("id")}:[/] {AnsiMarkup.Escape(systemDescriptor.PromptName)}  [dim]{SR.T("source")}:[/] {AnsiMarkup.Escape(SR.T(AgentPromptPresentation.ToSourceLabel(systemDescriptor.SourceKind)))}{systemReadOnly}{systemShadowed}\n[dim]{SR.T("path")}:[/] {AnsiMarkup.Escape(systemDescriptor.SourcePath)}";
        }

        if (_selectedRow is not { } row)
        {
            return $"[dim]{SR.T("No prompt selected.")}[/]";
        }

        var descriptor = row.Descriptor;
        var readOnly = descriptor.IsBuiltIn ? $" [warning]{SR.T("read-only")}[/]" : string.Empty;
        var shadowed = descriptor.IsShadowed && descriptor.ShadowedByPath is not null
            ? $" [warning]{SR.T("shadowed by {0}", AnsiMarkup.Escape(descriptor.ShadowedByPath))}[/]"
            : string.Empty;
        return $"[dim]{SR.T("id")}:[/] {AnsiMarkup.Escape(descriptor.PromptName)}  [dim]{SR.T("source")}:[/] {AnsiMarkup.Escape(SR.T(AgentPromptPresentation.ToSourceLabel(descriptor.SourceKind)))}{readOnly}{shadowed}\n[dim]{SR.T("path")}:[/] {AnsiMarkup.Escape(descriptor.SourcePath)}";
    }

    private string BuildStatusMarkup()
    {
        _ = _editVersion.Value;
        if (_statusMessage.Value is { } statusMessage)
        {
            return AnsiMarkup.Escape(statusMessage);
        }

        if (_activeTab == PromptResourceTab.SystemPrompt)
        {
            if (_selectedSystemRow is null)
            {
                return $"[dim]{SR.T("Create a global or project system prompt override to get started.")}[/]";
            }

            if (_selectedSystemRow.Descriptor.IsBuiltIn)
            {
                return $"[dim]{SR.T("Built-in system prompt content is read-only.")}[/]";
            }

            if (!ValidateEditor(out var systemValidationMessage, out _))
            {
                return $"[error]{AnsiMarkup.Escape(systemValidationMessage)}[/]";
            }

            return HasUnsavedChanges()
                ? $"[warning]{SR.T("Unsaved system prompt changes.")}[/]"
                : $"[success]{SR.T("System prompt matches the loaded file.")}[/]";
        }

        if (_selectedRow is null)
        {
            return $"[dim]{SR.T("Create a global or project prompt to get started.")}[/]";
        }

        if (_selectedRow.Descriptor.IsBuiltIn)
        {
            return $"[dim]{SR.T("Built-in prompt content is read-only.")}[/]";
        }

        if (!ValidateEditor(out var validationMessage, out _))
        {
            return $"[error]{AnsiMarkup.Escape(validationMessage)}[/]";
        }

        return HasUnsavedChanges()
            ? $"[warning]{SR.T("Unsaved prompt changes.")}[/]"
            : $"[success]{SR.T("Prompt matches the loaded file.")}[/]";
    }

    private void SetDialogStatus(string message, StatusTone tone)
    {
        _ = tone;
        _statusMessage.Value = message;
        _editVersion.Value++;
    }

    private void OnEditorChanged(object? sender, TextDocumentChangedEventArgs e)
    {
        _ = sender;
        _ = e;
        if (_suppressEditorChanged)
        {
            return;
        }

        _statusMessage.Value = null;
        _editVersion.Value++;
    }

    private void SetBodyText(string text)
    {
        _bodyEditor.TextDocument.Changed -= OnEditorChanged;
        _bodyEditor.TextDocument = new TextDocument(text ?? string.Empty);
        _bodyEditor.SyntaxHighlighter = CodeEditorFactory.CreateSyntaxHighlighter(PromptEditorFileName, PromptEditorLanguageId);
        _bodyEditor.TextDocument.Changed += OnEditorChanged;
    }

    private void RequestClose()
    {
        if (!HasUnsavedChanges())
        {
            Close();
            return;
        }

        new ConfirmationDialog(
            SR.T("Discard Prompt Changes?"),
            [SR.T("The selected prompt has unsaved changes."), SR.T("Close the prompt manager without saving them?")],
            SR.T("Discard"),
            ControlTone.Error,
            () =>
            {
                Close();
                return Task.CompletedTask;
            },
            _getBounds,
            () => _bodyEditor)
            .Show();
    }

    private void Close()
    {
        var app = _dialog?.App;
        _dialog?.Close();
        _dialog = null;
        if (_getFocusTarget() is { } focusTarget)
        {
            app?.Focus(focusTarget);
        }
    }

    private static Visual BuildPromptRowVisual(PromptRow row)
    {
        var descriptor = row.Descriptor;
        var source = SR.T(AgentPromptPresentation.ToSourceLabel(descriptor.SourceKind));
        var title = descriptor.IsShadowed
            ? $"[dim]{AnsiMarkup.Escape(descriptor.DisplayName)}[/]"
            : AnsiMarkup.Escape(descriptor.DisplayName);

        var status = descriptor.IsShadowed ? " " + SR.T("shadowed") : descriptor.IsBuiltIn ? " " + SR.T("read-only") : string.Empty;
        if (descriptor.Mode == PromptCompositionMode.Append)
        {
            status += " append";
        }

        return new OptionListItem(
            new Markup(title) { Wrap = false },
            new Markup($"[dim]{AnsiMarkup.Escape(source)}{AnsiMarkup.Escape(status)}[/]") { Wrap = false },
            new Markup($"[dim]{AnsiMarkup.Escape(descriptor.PromptName)} · {SR.T("system")}:{AnsiMarkup.Escape(descriptor.SystemPromptName)}[/]") { Wrap = false })
        {
            SearchText = $"{descriptor.DisplayName} {descriptor.PromptName} {descriptor.Description} {source}",
        };
    }

    private static Visual BuildSystemPromptRowVisual(SystemPromptRow row)
    {
        var descriptor = row.Descriptor;
        var source = SR.T(AgentPromptPresentation.ToSourceLabel(descriptor.SourceKind));
        var title = descriptor.IsShadowed
            ? $"[dim]{AnsiMarkup.Escape(descriptor.PromptName)}[/]"
            : AnsiMarkup.Escape(descriptor.PromptName);

        var status = descriptor.IsShadowed ? " " + SR.T("shadowed") : descriptor.IsBuiltIn ? " " + SR.T("read-only") : string.Empty;
        if (descriptor.Mode == PromptCompositionMode.Append)
        {
            status += " append";
        }

        return new OptionListItem(
            new Markup(title) { Wrap = false },
            new Markup($"[dim]{AnsiMarkup.Escape(source)}{AnsiMarkup.Escape(status)}[/]") { Wrap = false },
            new Markup($"[dim]{AnsiMarkup.Escape(descriptor.PromptName)}[/]") { Wrap = false })
        {
            SearchText = $"{descriptor.PromptName} {source}",
        };
    }

    private static CodeEditor CreateMarkdownEditor(string text)
        => CodeEditorFactory.Create(
            text,
            new CodeEditorFactoryOptions
            {
                FileName = PromptEditorFileName,
                LanguageId = PromptEditorLanguageId,
                MinHeight = 10,
            });

    private static string GetEditorText(CodeEditor editor)
    {
        return CodeEditorFactory.GetText(editor);
    }

    private string? GetSelectedPath()
        => _activeTab == PromptResourceTab.SystemPrompt
            ? _selectedSystemRow?.Descriptor.SourcePath
            : _selectedRow?.Descriptor.SourcePath;

    private static string? NormalizePromptId(string? value, PromptResourceTab resourceTab = PromptResourceTab.AgentPrompt)
    {
        var id = NormalizeRequiredText(value);
        if (id is null)
        {
            return null;
        }

        if (id.EndsWith(".prompt.md", StringComparison.OrdinalIgnoreCase))
        {
            id = id[..^".prompt.md".Length];
        }
        else if (resourceTab == PromptResourceTab.SystemPrompt && id.EndsWith(".system-prompt.md", StringComparison.OrdinalIgnoreCase))
        {
            id = id[..^".system-prompt.md".Length];
        }

        try { PromptResourceStore.ValidateId(id); }
        catch (ArgumentException) { return null; }
        return id;
    }

    private static string? NormalizeRequiredText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeOptionalText(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string NormalizeSystemName(string? value)
        => NormalizeRequiredText(value) ?? AgentPromptCatalog.DefaultPromptName;

    private static string ScopeLabel(PromptStorageScope scope)
        => scope == PromptStorageScope.Project ? SR.T("project") : SR.T("global");

    private static string ScopeTitle(PromptStorageScope scope)
        => scope == PromptStorageScope.Project ? SR.T("Project") : SR.T("Global");

    private static string ResourceLabel(PromptResourceTab resourceTab)
        => resourceTab == PromptResourceTab.SystemPrompt ? SR.T("system prompt") : SR.T("prompt");

    private static string ResourceTitle(PromptResourceTab resourceTab)
        => resourceTab == PromptResourceTab.SystemPrompt ? SR.T("System Prompt") : SR.T("Prompt");

    private static string ResourceSuffix(PromptResourceTab resourceTab)
        => resourceTab == PromptResourceTab.SystemPrompt ? ".system-prompt.md" : ".prompt.md";

    private sealed record PromptRow(AgentPromptDescriptor Descriptor);

    private sealed record SystemPromptRow(SystemPromptDescriptor Descriptor);

    private static PromptResourceKind ResourceKind(PromptResourceTab resourceTab)
        => resourceTab == PromptResourceTab.SystemPrompt ? PromptResourceKind.System : PromptResourceKind.Agent;

    private enum PromptResourceTab
    {
        AgentPrompt = 0,
        SystemPrompt = 1,
    }
}
