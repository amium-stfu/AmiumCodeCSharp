using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Classification;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;
using ScintillaNET;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization; // force English diagnostics
using System.IO;
using System.Linq;
using System.Text.RegularExpressions; // add near other using directives
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using AccessibilityCode = Microsoft.CodeAnalysis.Accessibility;
using RoslynDocument = Microsoft.CodeAnalysis.Document; // Alias gegen Kollision mit ScintillaNET.Document

namespace AmiumEditor
{
    public partial class AmiumEditorForm : Form
    {
        // Helper to satisfy any legacy references that still call FindDocument from the form level
        private RoslynDocument? FindDocument(string? file) => file == null ? null : _roslyn.GetDocument(file);

        private string? _currentFile;
        private string? _projectRoot;
        private RoslynServices _roslyn = new RoslynServices();
        private System.Windows.Forms.Timer _debounceTimer = new System.Windows.Forms.Timer();

        private enum EditorTheme { Light, Dark }
        private EditorTheme _currentTheme = EditorTheme.Light;

        // Fehler-Highlighting / Tooltips
        private List<(int start, int length, string message)> _errorSpans = new();
        private readonly List<Diagnostic> _currentDiagnostics = new();

        private bool _awaitingCtrlK; // für Tastatur-Akkord (Ctrl+K, Ctrl+C/U)
        private bool _awaitingCtrlM; // für Tastatur-Akkord (Ctrl+M, Ctrl+O/L)
        private readonly System.Windows.Forms.Timer _chordTimer = new() { Interval = 1500 };

        private SearchBar _searchBar = new();
        private ReplaceBar _replaceBar = new();
        private int _lastSearchPos = -1;
        private string? _projectSearchPatternCache;
        private string[]? _projectSearchFileCache;
        private int _projectSearchCurrentFileIndex = -1;
        private Point _editorTopRightCache;

        // --- neue Felder für Replace-Projekt-Suche ---
        private string? _replaceProjectPatternCache;
        private string[]? _replaceProjectFileCache;
        private int _replaceProjectCurrentFileIndex = -1;
        private int _replaceProjectLastPos = -1;

        public AmiumEditorForm()
        {
            InitializeComponent();
            // Grund-Einstellungen verschoben in Theme Methoden
        
            const int MARGIN_LINE_NUMBERS = 0;
            Editor.Margins[MARGIN_LINE_NUMBERS].Type = MarginType.Number;
            Editor.Margins[MARGIN_LINE_NUMBERS].Width = 40;

            Editor.WhitespaceSize = 2;
            Editor.ViewWhitespace = WhitespaceMode.Invisible;
            Editor.IndentationGuides = IndentView.LookBoth;

            //Highlighting

            // 0 = Errors (hast du)
            Editor.Indicators[0].Style = IndicatorStyle.Squiggle;
            Editor.Indicators[0].ForeColor = Color.Red;
            Editor.Indicators[0].Under = true;

            // 2..9 = Semantik-Overlay (Textfarbe oder Unterstreichung)
            Editor.Indicators[2].Style = IndicatorStyle.TextFore;   // Methoden
            Editor.Indicators[2].Under = true;
            Editor.Indicators[2].ForeColor = Color.DarkOrange;

            Editor.Indicators[3].Style = IndicatorStyle.TextFore;    // Klassen
            Editor.Indicators[3].ForeColor = Color.DarkViolet;

            Editor.Indicators[4].Style = IndicatorStyle.TextFore;    // Interfaces
            Editor.Indicators[4].ForeColor = Color.Red;

            Editor.Indicators[5].Style = IndicatorStyle.TextFore;    // Structs
            Editor.Indicators[5].ForeColor = Color.Firebrick;

            Editor.Indicators[6].Style = IndicatorStyle.TextFore;    // Enums
            Editor.Indicators[6].ForeColor = Color.FromArgb(0xCE, 0x91, 0x78);

            Editor.Indicators[7].Style = IndicatorStyle.TextFore;    // Delegates
            Editor.Indicators[7].ForeColor = Color.FromArgb(0xD4, 0xD4, 0xD4);


            Editor.Indicators[8].Style = IndicatorStyle.TextFore;    // Properties
            Editor.Indicators[8].ForeColor = Color.Black;

            Editor.Indicators[9].Style = IndicatorStyle.TextFore;    // Fields
            Editor.Indicators[9].ForeColor = Color.Black;

            // 10..12 zusätzliche Syntax (Keywords, Zahlen, Strings/Chars)
            Editor.Indicators[10].Style = IndicatorStyle.TextFore; // Keywords
            Editor.Indicators[10].ForeColor = Color.FromArgb(0x00, 0x33, 0xCC);
            Editor.Indicators[11].Style = IndicatorStyle.TextFore; // Numbers
            Editor.Indicators[11].ForeColor = Color.FromArgb(0x00, 0x80, 0x80);
            Editor.Indicators[12].Style = IndicatorStyle.TextFore; // Strings / Chars
            Editor.Indicators[12].ForeColor = Color.FromArgb(0xA3, 0x15, 0x15);

            Editor.Indicators[13].Style = IndicatorStyle.TextFore; // Kommentare
            Editor.Indicators[13].ForeColor = Color.FromArgb(0x00, 0x80, 0x00);

            InitializeFolding();
 

            Editor.Indicators[1].Style = IndicatorStyle.StraightBox;
            Editor.Indicators[1].Under = true;
            Editor.Indicators[1].ForeColor = Color.Red;

            Editor.UpdateUI += (s, e) =>
            {
                var caret = Editor.CurrentPosition;
                var bracePos1 = -1;
                if (caret > 0 && IsBrace(Editor.GetCharAt(caret - 1))) bracePos1 = caret - 1;
                else if (IsBrace(Editor.GetCharAt(caret))) bracePos1 = caret;
                var bracePos2 = bracePos1 >= 0 ? Editor.BraceMatch(bracePos1) : -1;
                Editor.BraceHighlight(bracePos1, bracePos2);
                if ((e.Change & UpdateChange.Selection) != 0 && Editor.CallTipActive)
                {
                    _ = TrySignatureHelpAsync(updateOnly: true);
                }
            };
            Editor.LexerName = "cpp";
            Editor.SetKeywords(0, CsKeywords);
            Editor.UseTabs = false;
            Editor.TabWidth = 4;
            Editor.IndentWidth = 4;
            Editor.WrapMode = WrapMode.None;
            var menu = new MenuStrip();
            var file = new ToolStripMenuItem("File");
            file.DropDownItems.Add("Open (Ctrl+O)", null, (_, __) => OpenFile());
            file.DropDownItems.Add("Save (Ctrl+S)", null, (_, __) => SaveFile());
            file.DropDownItems.Add("Save As (Ctrl+Shift+S)", null, (_, __) => SaveFileAs());
            menu.Items.Add(file);
            var theme = new ToolStripMenuItem("Switch Theme");
            theme.Click += (_, __) => ToggleTheme();
            menu.Items.Add(theme);
 
            MainMenuStrip = menu;
            Controls.Add(menu);
            menu.BringToFront();
            KeyPreview = true;
        
            Editor.CharAdded += async (s, e) =>
            {
                char c = (char)e.Char;

                // --- Smart Indent for newline ---
                if (c == '\n')
                {
                    try
                    {
                        int curLine = Editor.LineFromPosition(Editor.CurrentPosition);
                        if (curLine > 0)
                        {
                            var prev = Editor.Lines[curLine - 1];
                            string prevText = prev.Text.TrimEnd('\r', '\n');
                            int indent = prev.Indentation;
                            if (prevText.TrimEnd().EndsWith("{"))
                                indent += Editor.IndentWidth;
                            Editor.Lines[curLine].Indentation = indent;
                            int target = Editor.Lines[curLine].Position + Editor.Lines[curLine].Indentation;
                            Editor.GotoPosition(target);
                        }
                    }
                    catch { }
                    return; // nichts weiter bei reiner Zeilenumbruchsverarbeitung
                }

                // --- Smart Outdent für '}' ---
                if (c == '}')
                {
                    try
                    {
                        int bracePos = Editor.CurrentPosition - 1; // Position des eben geschriebenen '}'
                        int match = Editor.BraceMatch(bracePos);
                        if (match < 0)
                        {
                            // Manual fallback scan backwards to find matching '{'
                            int depth = 0;
                            for (int i = bracePos - 1; i >= 0; i--)
                            {
                                int ch = Editor.GetCharAt(i);
                                if (ch == '}') depth++;
                                else if (ch == '{')
                                {
                                    if (depth == 0) { match = i; break; }
                                    depth--;
                                }
                            }
                        }
                        int currentLine = Editor.LineFromPosition(bracePos);
                        int targetIndent = 0;
                        if (match >= 0)
                        {
                            int openLine = Editor.LineFromPosition(match);
                            targetIndent = Editor.Lines[openLine].Indentation;
                        }
                        else
                        {
                            // Heuristik: Vorherige nicht-leere Zeile
                            for (int l = currentLine - 1; l >= 0; l--)
                            {
                                string raw = Editor.Lines[l].Text.TrimEnd('\r', '\n');
                                if (raw.Trim().Length == 0) continue;
                                if (raw.TrimEnd().EndsWith("{"))
                                    targetIndent = Editor.Lines[l].Indentation;
                                else
                                    targetIndent = Math.Max(0, Editor.Lines[l].Indentation - Editor.IndentWidth);
                                break;
                            }
                        }
                        Editor.Lines[currentLine].Indentation = targetIndent;
                        Editor.GotoPosition(bracePos + 1);
                    }
                    catch { }
                }

                // --- Signature Help Trigger ---
                if (c == '(' || c == ',') { await TrySignatureHelpAsync(); }
                else if (c == ')' && Editor.CallTipActive) { Editor.CallTipCancel(); }

                // '.' → ggf Using + Completion
                if (c == '.')
                {
                    await TryAddUsingForIdentifierBeforeDotAsync();
                    await ShowCompletionAsync();
                    return;
                }

                // Buchstaben / Ziffern / '_' → Completion
                if (char.IsLetterOrDigit(c) || c == '_')
                {
                    await ShowCompletionAsync();
                }
                // andere Zeichen ignorieren
            };
            _debounceTimer.Interval = 200;
            // detach duplicate earlier Tick handler (kept single consolidated one)
            _debounceTimer.Tick -= async (s, e) => { _debounceTimer.Stop(); await PushBufferToRoslynAsync(); await RefreshSemanticOverlaysAsync(); }; // detach legacy
            _debounceTimer.Tick -= async (s, e) => { _debounceTimer.Stop(); await PushBufferToRoslynAsync(); await RefreshSemanticOverlaysAsync(); await RefreshDiagnosticsAsync(); }; // detach duplicate
            _debounceTimer.Tick += async (s, e) => { _debounceTimer.Stop(); await PushBufferToRoslynAsync(); await RefreshSemanticOverlaysAsync(); await RefreshDiagnosticsAsync(); };
            Editor.TextChanged += (s, e) => { _debounceTimer.Stop(); _debounceTimer.Start(); };

            // Fehler-Tooltip (CallTip) via Dwell
            Editor.MouseDwellTime = 500; // ms
            Editor.DwellStart += (s, e) =>
            {
                if (e.Position < 0) return;
                // Suche erstes Matching
                var hit = _errorSpans.FirstOrDefault(span => e.Position >= span.start && e.Position < span.start + span.length);
                if (hit.length > 0)
                {
                    if (!Editor.CallTipActive) Editor.CallTipShow(e.Position, hit.message);
                }
            };
            Editor.DwellEnd += (s, e) =>
            {
                if (Editor.CallTipActive) Editor.CallTipCancel();
            };

            // Automatisches Folden aktivieren (zeigt +/- Marker und reagiert auf Klicks)
            Editor.AutomaticFold = (AutomaticFold.Show | AutomaticFold.Click | AutomaticFold.Change);
            Editor.SetFoldFlags(FoldFlags.LineAfterContracted);

            InitEditorContextMenu();
            _chordTimer.Tick += (s, e) => { _awaitingCtrlK = false; _chordTimer.Stop(); };
            _chordTimer.Tick += (s, e) => { _awaitingCtrlM = false; _chordTimer.Stop(); };

            // Ergänze Akkord Shortcuts Kommentar / Uncomment
            KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.K)
                {
                    _awaitingCtrlK = true;
                    _chordTimer.Stop();
                    _chordTimer.Start();
                    e.SuppressKeyPress = true;
                    return;
                }
                if (_awaitingCtrlK && e.Control && e.KeyCode == Keys.C)
                {
                    e.SuppressKeyPress = true;
                    _awaitingCtrlK = false; _chordTimer.Stop();
                    CommentSelection();
                    return;
                }
                if (_awaitingCtrlK && e.Control && e.KeyCode == Keys.U)
                {
                    e.SuppressKeyPress = true;
                    _awaitingCtrlK = false; _chordTimer.Stop();
                    UncommentSelection();
                    return;
                }

            };
            KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.M)
                {
                    _awaitingCtrlM = true;
                    _chordTimer.Stop();
                    _chordTimer.Start();
                    e.SuppressKeyPress = true;
                    return;
                }
                if (_awaitingCtrlM && e.Control && e.KeyCode == Keys.O)
                {
                    e.SuppressKeyPress = true;
                    _awaitingCtrlM = false; _chordTimer.Stop();
                    CollapseAllInnerBlocksExceptOuter();
                    return;
                }
                if (_awaitingCtrlM && e.Control && e.KeyCode == Keys.L)
                {
                    e.SuppressKeyPress = true;
                    _awaitingCtrlM = false; _chordTimer.Stop();
                    ExpandAllBlocksAtCaret();
                    return;
                }

            };

            // SearchBar einbinden (rechte obere Ecke)
            _searchBar.Visible = false;
            _searchBar.FindNextRequested += (s, e) => ExecuteSearch(next: true);
            _searchBar.CloseRequested += (s, e) => { _searchBar.Visible = false; Editor.Focus(); };
            Controls.Add(_searchBar);
            _searchBar.BringToFront();
            Resize += (_, __) => PositionSearchBar();
            PositionSearchBar();

            // ReplaceBar einbinden (rechts unter SearchBar)
            _replaceBar.Visible = false;
            _replaceBar.FindNextRequested += (s,e)=> ReplaceFindNext();
            _replaceBar.ReplaceRequested += (s,e)=> ReplaceSingle();
            _replaceBar.ReplaceAllRequested += (s,e)=> ReplaceAll();
            _replaceBar.CloseRequested += (s,e)=> { _replaceBar.Visible = false; Editor.Focus(); };
            Controls.Add(_replaceBar);
            _replaceBar.BringToFront();

            KeyDown += (s,e)=>
            {
                if (e.Control && e.KeyCode == Keys.H)
                {
                    e.SuppressKeyPress = true;
                    ShowReplaceBar();
                }
            };

            KeyDown += async (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.F)
                {
                    e.SuppressKeyPress = true;
                    ShowSearchBar();
                }
                else if (e.KeyCode == Keys.F3)
                {
                    e.SuppressKeyPress = true;
                    ExecuteSearch(next:true);
                }
            };

            ApplyLightTheme();
        }

        // UI Invoke Helper
        private void OnUi(Action a)
        {
            if (IsDisposed) return;
            if (InvokeRequired) BeginInvoke(a); else a();
        }

        private static bool IsBrace(int c) => c is '(' or ')' or '[' or ']' or '{' or '}';

        private static readonly string CsKeywords = "abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while var dynamic partial record global alias async await nameof when where yield get set add remove file required scoped nint nuint not and or";

        private static readonly string[] FallbackKeywords = new[] {
            "System","public","private","protected","internal","class","interface","struct","record","void","string","int","var","using","namespace","return","async","await","new","if","else","for","foreach","while","switch","case","break","continue","try","catch","finally","true","false","null","partial","static","readonly","override","virtual","sealed","params","out","ref" };

        // --- Helper (bereinigt) -------------------------------------------------
        private static readonly Regex RxTypeDecl = new(@"\b(class|record|struct|interface)\s+([A-Za-z_][A-ZaZ0-9_]*)", RegexOptions.Compiled);
        private static readonly Regex RxVarDecl = new(@"\b(?:(?:public|private|protected|internal|static|readonly|volatile|const|ref|out|in|unsafe|sealed|new|partial|extern)\s+)*([A-ZaZ_][A-ZaZ0-9_<>,\.?]*)\s+(?<name>[A-ZaZ_][A-ZaZ0-9_]*)\s*(?=[=;,)\r\n])", RegexOptions.Compiled);
        private static readonly Regex RxPropertyDecl = new(@"\b(?:(?:public|private|protected|internal|static|readonly|sealed|new|partial)\s+)*([A-ZaZ_][A-ZaZ0-9_<>,\.?]*)\s+(?<pname>[A-ZaZ_][A-ZaZ0-9_]*)\s*\{", RegexOptions.Compiled);
        private static readonly Regex RxParameter = new(@"[(,]\s*(?:this\s+)?(?:ref|out|in\s+)?[A-Za-z_][A-ZaZ0-9_<>,\.?]*\s+(?<param>[A-ZaZ_][A-ZaZ0-9_]*)\s*(?=,|\)|=)", RegexOptions.Compiled);

        private List<string> ExtractLocalTypeNames(string text)
        {
            var list = new List<string>();
            foreach (Match m in RxTypeDecl.Matches(text)) if (m.Success) list.Add(m.Groups[2].Value);
            return list;
        }
        private HashSet<string> CollectDeclaredIdentifiers(string text, int caret)
        {
            if (caret < text.Length) text = text[..caret];
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in RxVarDecl.Matches(text)) if (m.Success) set.Add(m.Groups["name"].Value);
            foreach (Match m in RxPropertyDecl.Matches(text)) if (m.Success) set.Add(m.Groups["pname"].Value);
            foreach (Match m in RxParameter.Matches(text)) if (m.Success) set.Add(m.Groups["param"].Value);
            return set;
        }
        private IEnumerable<string> SuggestVariableNames(string typeName)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            var merged = string.Concat(typeName.Split('_', StringSplitOptions.RemoveEmptyEntries));
            if (merged.Length > 0) set.Add(char.ToLowerInvariant(merged[0]) + merged[1..]);
            var tokens = typeName.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length > 0)
            {
                var first = tokens[0]; set.Add(char.ToLowerInvariant(first[0]) + first[1..]);
                var last = tokens[^1]; set.Add(char.ToLowerInvariant(last[0]) + last[1..]);
                if (tokens.Any(t => t.Equals("Page", StringComparison.OrdinalIgnoreCase)) || typeName.Contains("Page", StringComparison.Ordinal)) set.Add("page");
                if (tokens.Length > 1 && tokens[0].Equals("Page", StringComparison.OrdinalIgnoreCase)) set.Add("page" + last);
            }
            return set;
        }
        private string GetPreviousIdentifier(int position)
        {
            int pos = position - 1; while (pos >= 0 && char.IsWhiteSpace((char)Editor.GetCharAt(pos))) pos--; if (pos < 0) return string.Empty;
            int end = pos; while (pos >= 0) { char ch = (char)Editor.GetCharAt(pos); if (!(char.IsLetterOrDigit(ch) || ch == '_')) break; pos--; }
            int start = pos + 1; return end >= start ? Editor.GetTextRange(start, end - start + 1) : string.Empty;
        }
        private bool IsInMemberAccessContext(int caret)
        {
            if (caret <= 0) return false;
            int pos = caret - 1;
            while (pos >= 0)
            {
                char ch = (char)Editor.GetCharAt(pos);
                if (char.IsLetterOrDigit(ch) || ch == '_') pos--; else break;
            }
            return pos >= 0 && Editor.GetCharAt(pos) == '.';
        }
        private string GetCurrentIdentifierPrefix(int caret)
        {
            if (caret == 0) return string.Empty;
            int pos = caret - 1; while (pos >= 0) { char ch = (char)Editor.GetCharAt(pos); if (!(char.IsLetterOrDigit(ch) || ch == '_')) break; pos--; }
            int start = pos + 1; return Editor.GetTextRange(start, caret - start);
        }

        private async Task TryAddUsingForIdentifierBeforeDotAsync()
        {
            if (_currentFile == null || !_roslyn.IsProjectLoaded) return;
            int caret = Editor.CurrentPosition;
            int dotPos = caret - 1; // just inserted '.'
            if (dotPos <= 0) return;
            int pos = dotPos - 1;
            while (pos >= 0)
            {
                char ch = (char)Editor.GetCharAt(pos);
                if (!(char.IsLetterOrDigit(ch) || ch == '_')) break;
                pos--;
            }
            int start = pos + 1;
            if (start >= dotPos) return;
            string ident = Editor.GetTextRange(start, dotPos - start);
            if (string.IsNullOrWhiteSpace(ident)) return;
            char prev = start > 0 ? (char)Editor.GetCharAt(start - 1) : '\0';
            if (prev == ')') return; // probable method call
            var newText = await _roslyn.AddUsingIfUniqueTypeAsync(_currentFile, Editor.Text, ident);
            if (newText != null && !ReferenceEquals(newText, Editor.Text))
            {
                int oldPos = Editor.CurrentPosition;
                Editor.Text = newText;
                Editor.GotoPosition(Math.Min(oldPos, Editor.TextLength));
            }
        }

        // ---------------- File I/O ----------------
        private void OpenFile()
        {
            using var ofd = new OpenFileDialog { Filter = "C# files|*.cs|All files|*.*" };
            if (ofd.ShowDialog(this) == DialogResult.OK)
            {
                _currentFile = ofd.FileName;
                Editor.Text = File.ReadAllText(_currentFile);
                Text = $"MiniCodeStudio - {Path.GetFileName(_currentFile)}";
                var csproj = FindCsprojNear(_currentFile);
                if (csproj != null) { _projectRoot = Path.GetDirectoryName(csproj); _ = _roslyn.LoadProjectAsync(csproj); LoadProjectTree(); }
                _ = _roslyn.UpdateOpenDocumentAsync(_currentFile, Editor.Text); // sync new file with Roslyn
                _ = RefreshSemanticOverlaysAsync();
                //Editor.Colourise(0, -1); // aktualisiert Folding Infos
            }
        }
        private void SaveFile() { if (string.IsNullOrEmpty(_currentFile)) { SaveFileAs(); return; } File.WriteAllText(_currentFile!, Editor.Text); }
        private void SaveFileAs()
        { using var sfd = new SaveFileDialog { Filter = "C# files|*.cs|All files|*.*" }; if (sfd.ShowDialog(this) == DialogResult.OK) { _currentFile = sfd.FileName; SaveFile(); } }
        private void OpenFile(string path)
        { _currentFile = path; Editor.Text = File.ReadAllText(_currentFile); Text = $"MiniCodeStudio - {Path.GetFileName(_currentFile)}"; _ = _roslyn.UpdateOpenDocumentAsync(_currentFile, Editor.Text); var csproj = FindCsprojNear(_currentFile); if (csproj != null) _ = _roslyn.LoadProjectAsync(csproj); InitializeFolding(); _ = RefreshSemanticOverlaysAsync(); }
        private static string? FindCsprojNear(string filePath)
        { var dir = new DirectoryInfo(Path.GetDirectoryName(filePath)!); while (dir != null) { var cand = dir.GetFiles("*.csproj").FirstOrDefault(); if (cand != null) return cand.FullName; dir = dir.Parent; } return null; }
        public void SetProjectRoot(string path) { if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path)) _projectRoot = path; }
        public void AutoOpenFirstFile()
        {
            string? root = _projectRoot; if (root == null && !string.IsNullOrEmpty(_currentFile)) root = Path.GetDirectoryName(_currentFile); if (root == null) return;
            string[] preferredDirs = { "Pages", "Shared" }; foreach (var d in preferredDirs) { var dirPath = Path.Combine(root, d); if (Directory.Exists(dirPath)) { var first = Directory.GetFiles(dirPath, "*.cs", SearchOption.AllDirectories).FirstOrDefault(); if (first != null) { OpenFile(first); return; } } }
            var any = Directory.GetFiles(root, "*.cs", SearchOption.AllDirectories).FirstOrDefault(); if (any != null) OpenFile(any);
        }

        // ---------------- Roslyn wiring / Completion ----------------
        private async Task PushBufferToRoslynAsync() { if (_currentFile == null) return; await _roslyn.UpdateOpenDocumentAsync(_currentFile, Editor.Text); }

        private async Task ShowCompletionAsync()
        {
            if (_currentFile == null) return;
            int caret = Editor.CurrentPosition;
            string prefix = GetCurrentIdentifierPrefix(caret);
            bool afterDot = caret > 0 && Editor.GetCharAt(caret - 1) == '.';
            bool inMemberAccess = !afterDot && IsInMemberAccessContext(caret);
            CompletionItem[] roslynItems = Array.Empty<CompletionItem>(); int roslynSpanStart = caret;
            if (_roslyn.IsProjectLoaded) { try { (roslynItems, roslynSpanStart) = await _roslyn.GetCompletionsAsync(_currentFile, Editor.Text, caret); } catch { roslynItems = Array.Empty<CompletionItem>(); roslynSpanStart = caret; } }
            if (roslynItems.Length == 0 && prefix.Length > 0) roslynSpanStart = caret - prefix.Length;
            var suggestions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var it in roslynItems) if (!string.IsNullOrWhiteSpace(it.DisplayText)) suggestions.Add(it.DisplayText);
            if (afterDot || inMemberAccess)
            {
                if (prefix.Length > 0) suggestions = suggestions.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.Ordinal);
                if (suggestions.Count == 0) return;
                var orderedMA = suggestions.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
                var listMA = string.Join(" ", orderedMA);
                int replaceLenMA = prefix.Length; // nutze Prefix-Länge für stabile inkrementelle Filterung
                if (replaceLenMA < 0) replaceLenMA = 0;
                Editor.AutoCSeparator = ' '; Editor.AutoCStops("()[]{}.:,;+-*/%=!<>?&|^~ "); Editor.AutoCSetFillUps("()[]{}.;, "); Editor.AutoCShow(replaceLenMA, listMA); return;
            }
            var localTypes = ExtractLocalTypeNames(Editor.Text);
            foreach (var t in localTypes) if (prefix.Length == 0 || t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) suggestions.Add(t);
            if (prefix.Length > 0)
            {
                foreach (var id in CollectDeclaredIdentifiers(Editor.Text, caret)) if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) suggestions.Add(id);
                foreach (var k in FallbackKeywords) if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) suggestions.Add(k);
                int prefixStart = caret - prefix.Length; var prev = GetPreviousIdentifier(prefixStart);
                if (!string.IsNullOrEmpty(prev) && (localTypes.Contains(prev) || suggestions.Contains(prev)))
                    foreach (var vn in SuggestVariableNames(prev)) if (vn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) suggestions.Add(vn);
                if (_roslyn.IsProjectLoaded)
                {
                    // directe LookupSymbols-Auswertung
                    var members = await _roslyn.LookupInstanceMemberNamesAsync(_currentFile, Editor.Text, caret);
                    foreach (var m in members) if (m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) suggestions.Add(m);
                    // hierarchische enumeration als Fallback (stellt sicher dass z.B. 'View' auftaucht)
                    var hierarchyMembers = await _roslyn.EnumerateHierarchyInstanceMembersAsync(_currentFile, Editor.Text, caret);
                    foreach (var hm in hierarchyMembers) if (hm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) suggestions.Add(hm);
                }
                if (_roslyn.IsProjectLoaded && prefix.Length >= 1)
                {
                    var projectTypes = await _roslyn.FindTypeCandidatesAsync(_currentFile, Editor.Text, prefix);
                    foreach (var t in projectTypes)
                    {
                        if (!suggestions.Contains(t)) suggestions.Add(t);
                    }
                }
            }
            if (suggestions.Count == 0)
            {
                // Keep existing list if still active (avoid flicker when temporarily empty)
                if (Editor.AutoCActive) return; else return; // nothing to show
            }
            // determine anchor for replaceLen (scan back over identifier)
            int anchor = caret;
            while (anchor > 0)
            {
                char ch = (char)Editor.GetCharAt(anchor - 1);
                if (char.IsLetterOrDigit(ch) || ch == '_') anchor--; else break;
            }
            var ordered = suggestions.OrderBy(s => (char.IsUpper(s.FirstOrDefault()) ? "1" : "2") + s, StringComparer.OrdinalIgnoreCase).ToArray();
            var list = string.Join(" ", ordered);
            int replaceLen = caret - anchor;
            if (replaceLen < 0) replaceLen = 0;
            if (replaceLen > prefix.Length) replaceLen = prefix.Length; // safety
            Editor.AutoCSeparator = ' ';
            Editor.AutoCStops("()[]{}.:,;+-*/%=!<>?&|^~ ");
            Editor.AutoCSetFillUps("()[]{}.;, ");
            Editor.AutoCShow(replaceLen, list);
        }

        private async Task GoToDefinitionAsync()
        {
            if (_currentFile == null) return; var caret = Editor.CurrentPosition; var loc = await _roslyn.GoToDefinitionAsync(_currentFile, Editor.Text, caret); if (loc == null) return; var (filePath, line, column) = loc.Value; if (!string.Equals(_currentFile, filePath, StringComparison.OrdinalIgnoreCase)) { _currentFile = filePath; Editor.Text = File.ReadAllText(_currentFile); Text = $"MiniCodeStudio - {Path.GetFileName(_currentFile)}"; }
            var pos = GetPositionFromLineColumn(Editor, line, column); Editor.GotoPosition(pos); Editor.ScrollCaret();
        }
        private async Task RenameSymbolAsync()
        {
            if (_currentFile == null) return;
            if (!_roslyn.IsProjectLoaded)
            {
                MessageBox.Show(this, "Project not loaded – open a .csproj based file first.", "Rename", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Zustand merken
            int caretBefore = Editor.CurrentPosition;
            int selStartBefore = Editor.SelectionStart;
            int selEndBefore = Editor.SelectionEnd;
            int firstVisibleBefore = Editor.FirstVisibleLine;          // obere sichtbare Zeile
            int caretLineBefore = Editor.LineFromPosition(caretBefore); // Zeile des Carets
            int offsetFromTop = caretLineBefore - firstVisibleBefore;  // relativer Abstand
            int xOffsetBefore = Editor.XOffset;                        // Horizontal-Scroll

            var input = Microsoft.VisualBasic.Interaction.InputBox("Neuer Name:", "Rename Symbol", "NewName");
            if (string.IsNullOrWhiteSpace(input)) return;
            string newName = input.Trim();

            var renameResult = await _roslyn.RenameSymbolAsync(_currentFile, Editor.Text, caretBefore, newName);
            if (renameResult == null || renameResult.Count == 0)
            {
                MessageBox.Show(this, "Rename failed (symbol not found or no changes).", "Rename", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Text ggf. aktualisieren
            if (renameResult.TryGetValue(_currentFile, out var newText) && !string.Equals(newText, Editor.Text, StringComparison.Ordinal))
            {
                Editor.Text = newText; // setzt Scroll & Caret zurück
            }

            // Alle geänderten Dateien speichern
            foreach (var kv in renameResult)
            {
                try { File.WriteAllText(kv.Key, kv.Value); } catch { }
            }

            // Caret/Selektion wiederherstellen (clampen)
            int newLen = Editor.TextLength;
            int newCaret = Math.Min(caretBefore, newLen);
            int newSelStart = Math.Min(selStartBefore, newLen);
            int newSelEnd = Math.Min(selEndBefore, newLen);
            Editor.SetSelection(newSelEnd, newSelStart);
            Editor.GotoPosition(newCaret);

            // Viewport-Restore Funktion
            void RestoreViewport()
            {
                // Ziel: gleiche relative Caret-Position beibehalten
                int caretLineNow = Editor.LineFromPosition(Editor.CurrentPosition);
                int desiredFirst = caretLineNow - offsetFromTop;
                int totalLines = Editor.Lines.Count;
                if (desiredFirst < 0) desiredFirst = 0;
                if (desiredFirst > totalLines - 1) desiredFirst = Math.Max(0, totalLines - 1);
                int diff = desiredFirst - Editor.FirstVisibleLine;
                if (diff != 0)
                {
                    Editor.LineScroll(0, diff);
                }
                try { Editor.XOffset = xOffsetBefore; } catch { }
            }

            // Sofort versuchen
            RestoreViewport();
            // Noch vor Analyse erneut planen (falls Scintilla nach GotoPosition autoscrollt)
            BeginInvoke(new Action(RestoreViewport));

            // Analyse starten (kann Layout/Indicators ändern)
            await RefreshSemanticOverlaysAsync();
            await RefreshDiagnosticsAsync();

            // Mehrfach verzögert nochmal justieren um spätes Autoscroll zu überstimmen
            int attempts = 0;
            var timer = new System.Windows.Forms.Timer { Interval = 20 };
            timer.Tick += (s, e) =>
            {
                attempts++;
                RestoreViewport();
                // Caret nur scrollen falls außerhalb – damit kein Jump ans Ende
                int top = Editor.FirstVisibleLine;
                int visible = Editor.LinesOnScreen;
                int bottom = top + visible - 1;
                int cl = Editor.LineFromPosition(Editor.CurrentPosition);
                if (cl < top || cl > bottom) Editor.ScrollCaret();
                if (attempts >= 5)
                {
                    timer.Stop();
                    timer.Dispose();
                }
            };
            timer.Start();
        }
        private void ToggleFoldAtCaret() { var line = Editor.LineFromPosition(Editor.CurrentPosition); Editor.Lines[line].ToggleFold(); }
        private static int GetPositionFromLineColumn(Scintilla ed, int line, int column) => ed.Lines[line].Position + column;
        private void TreeProject_NodeMouseDoubleClick(object? sender, TreeNodeMouseClickEventArgs e)
        { if (e.Node?.Tag is string path && File.Exists(path) && Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase)) { OpenFile(path); Editor.Focus(); } }
        private void LoadProjectTree()
        {
            ProjectTree.BeginUpdate();
            ProjectTree.Nodes.Clear(); 
            ProjectTree.Font = new Font("Calibri", 12);
            string root = _projectRoot; 
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) 
            { ProjectTree.Nodes.Add("(Kein Projektordner gefunden)"); 
                ProjectTree.EndUpdate(); 
                return; 
            }
            ProjectTree.ImageList = imageList1; 
            var rootNode = new TreeNode(Path.GetFileName(root)) 
            { 
                Tag = root, 
                ImageIndex = 1 
            }; 
            ProjectTree.Nodes.Add(rootNode); 
            string[] wantedDirs = { "Pages", "Shared", "dlls" };
            foreach (var dirName in wantedDirs) 
            { 
                string dirPath = Path.Combine(root, dirName); 
                if (Directory.Exists(dirPath)) 
                { 
                    var node = new TreeNode(dirName) { Tag = dirPath, ImageIndex = 2 }; 
                    rootNode.Nodes.Add(node); 
                    AddDirectoryNodes(node, dirPath); 
                } 
            }
            rootNode.ExpandAll(); ProjectTree.EndUpdate();
        }
        private void AddDirectoryNodes(TreeNode parent, string path)
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(path)) { var name = Path.GetFileName(dir); if (name.StartsWith('.')) continue; var n = new TreeNode(name) { Tag = dir, ImageIndex = 2 }; parent.Nodes.Add(n); AddDirectoryNodes(n, dir); }
                foreach (var file in Directory.GetFiles(path, "*.*", SearchOption.TopDirectoryOnly)) { var ext = Path.GetExtension(file).ToLowerInvariant(); if (ext is ".cs" or ".txt" or ".json" or ".editorconfig") { var fname = Path.GetFileName(file); if (fname.Equals("dummy.cs", StringComparison.OrdinalIgnoreCase) || fname.Equals("SignalPool.cs", StringComparison.OrdinalIgnoreCase)) continue; parent.Nodes.Add(new TreeNode(fname) { Tag = file, ImageIndex = 3 }); } }
            }
            catch { }
        }
        private void InitializeFolding()
        {
            const int MARGIN_FOLD = 2;
            Editor.SetProperty("fold", "1");
            Editor.SetProperty("fold.compact", "1");
            Editor.SetProperty("fold.preprocessor", "1");
            Editor.Margins[MARGIN_FOLD].Type = MarginType.Symbol;
            Editor.Margins[MARGIN_FOLD].Sensitive = true;
            Editor.Margins[MARGIN_FOLD].Mask = Marker.MaskFolders;
            Editor.Margins[MARGIN_FOLD].Width = 16;
            Editor.Markers[Marker.Folder].Symbol = MarkerSymbol.Arrow;
            Editor.Markers[Marker.FolderOpen].Symbol = MarkerSymbol.ArrowDown;
            Editor.Markers[Marker.FolderSub].Symbol = MarkerSymbol.VLine;
            Editor.Markers[Marker.FolderTail].Symbol = MarkerSymbol.LCorner;
            Editor.Markers[Marker.FolderMidTail].Symbol = MarkerSymbol.TCorner;
            Editor.Markers[Marker.FolderEnd].Symbol = MarkerSymbol.Arrow;
            Editor.Markers[Marker.FolderOpenMid].Symbol = MarkerSymbol.ArrowDown;

            int[] folderMarkers = new[] {
            Marker.Folder,
            Marker.FolderOpen,
            Marker.FolderEnd,
            Marker.FolderOpenMid,
            Marker.FolderMidTail,
            Marker.FolderSub,
            Marker.FolderTail
            };

            var fore = Color.FromArgb(0x60, 0x60, 0x60);
            var back = Color.FromArgb(0xE0, 0xE0, 0xE0);

            if (_currentTheme == EditorTheme.Dark)
            {
                fore = Color.DarkGray;
                back = Color.DarkGray;
            }
            else
            {
                fore = Color.DarkGray;
                back = Color.DarkGray;
            }

           
            foreach (var i in folderMarkers)
            { Editor.Markers[i].SetForeColor(fore); 
              Editor.Markers[i].SetBackColor(back);
            }

            Editor.AutomaticFold = AutomaticFold.Show | AutomaticFold.Click | AutomaticFold.Change;
        }

        // Semantic Highlighting
        private async Task RefreshSemanticOverlaysAsync()
        {
            if (_currentFile == null) return;
            if (!_roslyn.IsProjectLoaded) return; // Roslyn noch nicht bereit
            if (Editor.TextLength > 500_000) return; // große Dateien überspringen
            try
            {
                await _roslyn.UpdateOpenDocumentAsync(_currentFile, Editor.Text);
                var doc = _roslyn.GetDocument(_currentFile);
                if (doc == null) return;
                var text = await doc.GetTextAsync();
                var span = new TextSpan(0, text.Length);
                var classified = await Classifier.GetClassifiedSpansAsync(doc, span);

                var buckets = new Dictionary<int, List<(int s, int l)>>
                {
                    [2] = new(), // Methoden
                    [3] = new(), // Klassen / Records
                    [4] = new(), // Interfaces
                    [5] = new(), // Structs
                    [6] = new(), // Enums
                    [7] = new(), // Delegates
                    [8] = new(), // Properties
                    [9] = new(), // Fields
                    [10] = new(), // Keywords
                    [11] = new(), // Numbers
                    [12] = new(), // Strings / Chars
                    [13] = new(), // Comments
                };

                var map = new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    [ClassificationTypeNames.MethodName] = 2,
                    [ClassificationTypeNames.ExtensionMethodName] = 2,
                    [ClassificationTypeNames.ClassName] = 3,
                    ["record class name"] = 3, // falls Roslyn andere Klassifikation liefert
                    [ClassificationTypeNames.InterfaceName] = 4,
                    [ClassificationTypeNames.StructName] = 5,
                    [ClassificationTypeNames.EnumName] = 6,
                    [ClassificationTypeNames.DelegateName] = 7,
                    [ClassificationTypeNames.PropertyName] = 8,
                    [ClassificationTypeNames.FieldName] = 9,
                    [ClassificationTypeNames.Keyword] = 10,
                    [ClassificationTypeNames.NumericLiteral] = 11,
                    [ClassificationTypeNames.StringLiteral] = 12,
                    [ClassificationTypeNames.VerbatimStringLiteral] = 12,
                    [ClassificationTypeNames.Comment] = 13,
                    [ClassificationTypeNames.XmlDocCommentText] = 13,
                };

                int docLen = Editor.TextLength;
                const int maxPerBucket = 4000;
                foreach (var c in classified)
                {
                    if (!map.TryGetValue(c.ClassificationType, out int ind)) continue;
                    int start = Math.Max(0, Math.Min(c.TextSpan.Start, docLen));
                    int len = Math.Max(0, Math.Min(c.TextSpan.Length, docLen - start));
                    if (len == 0) continue;
                    var list = buckets[ind];
                    if (list.Count < maxPerBucket)
                        list.Add((start, len));
                }

                OnUi(() =>
                {
                    foreach (var ind in buckets.Keys)
                    {
                        Editor.IndicatorCurrent = ind;
                        Editor.IndicatorClearRange(0, docLen);
                    }
                    foreach (var (ind, list) in buckets)
                    {
                        if (list.Count == 0) continue;
                        Editor.IndicatorCurrent = ind;
                        foreach (var (s, l) in list)
                            Editor.IndicatorFillRange(s, l);
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Semantic overlay error: " + ex.Message);
            }
        }

        private async Task RefreshDiagnosticsAsync()
        {
            if (_currentFile == null) return;
            try
            {
                string buffer = Editor.Text;
                var collected = new List<Diagnostic>();

                if (_roslyn.IsProjectLoaded)
                {
                    await _roslyn.UpdateOpenDocumentAsync(_currentFile, buffer);
                    var doc = _roslyn.GetDocument(_currentFile);
                    if (doc != null)
                    {
                        var tree = await doc.GetSyntaxTreeAsync();
                        if (tree != null) collected.AddRange(tree.GetDiagnostics());

                        var model = await doc.GetSemanticModelAsync();
                        if (model != null) collected.AddRange(model.GetDiagnostics());
    
                        var comp = await doc.Project.GetCompilationAsync();
                        if (comp != null && tree != null)
                        {
                            collected.AddRange(comp.GetDiagnostics()
                                .Where(d => d.Location.IsInSource && d.Location.SourceTree == tree));
                        }
                    }
                }
                else
                {
                    // Fallback: eigene Compilation mit Basis-Referenzen erstellen
                    var tree = CSharpSyntaxTree.ParseText(buffer);
                    var refs = GetBasicMetadataReferences();
                    var compilation = CSharpCompilation.Create("Live",
                        new[] { tree },
                        refs,
                        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                    collected.AddRange(compilation.GetDiagnostics());
                }

                var final = collected
                    .Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsSuppressed && d.Location.IsInSource)
                    .GroupBy(d => (d.Id, d.Location.SourceSpan.Start, d.Location.SourceSpan.Length))
                    .Select(g => g.First())
                    .ToList();

                var errorSpansTmp = new List<(int start, int length, string message)>();
                foreach (var d in final)
                {
                    var (s, l) = GetNiceErrorRange(d);
                    if (l <= 0) l = 1;
                    s = Math.Max(0, Math.Min(s, Editor.TextLength));
                    l = Math.Max(1, Math.Min(l, Editor.TextLength - s));
                    errorSpansTmp.Add((s, l, d.GetMessage(CultureInfo.GetCultureInfo("en-US"))));
                }

                OnUi(() =>
                {
                    Editor.IndicatorCurrent = 0;
                    Editor.IndicatorClearRange(0, Editor.TextLength);
                    foreach (var tup in errorSpansTmp)
                        Editor.IndicatorFillRange(tup.start, tup.length);
                    _errorSpans = errorSpansTmp;
                    _currentDiagnostics.Clear();
                    _currentDiagnostics.AddRange(final);
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Diagnostics error: " + ex.Message);
            }
        }

        // Hilfsfunktionen für ansehnliche Fehlerspannen
        private (int start, int len) GetNiceErrorRange(Diagnostic d)
        {
            var span = d.Location.SourceSpan;
            int docLen = Editor.TextLength;

            // Spezieller Fall fehlendes Semikolon
            if (d.Id == "CS1002") // ; expected
            {
                if (TryGetMissingSemicolonRange(span.Start, out int s, out int l)) return (s, l);
            }

            // Normale Wort-Umrandung
            int s1 = Editor.WordStartPosition(Math.Max(0, span.Start), true);
            int e1 = Editor.WordEndPosition(Math.Min(docLen, span.Start + Math.Max(1, span.Length)), true);
            if (e1 > s1) return (s1, Math.Min(docLen - s1, e1 - s1));

            // Rückwärts zum nächsten Token
            int p = Math.Max(0, Math.Min(docLen - 1, span.Start));
            string txt = Editor.Text;
            while (p > 0 && char.IsWhiteSpace(txt[p])) p--;
            s1 = Editor.WordStartPosition(p, true);
            e1 = Editor.WordEndPosition(p, true);
            if (e1 > s1) return (s1, e1 - s1);

            // Fallback: einzelnes Zeichen
            int start = Math.Max(0, Math.Min(span.Start, docLen - 1));
            return (start, 1);
        }

        private bool TryGetMissingSemicolonRange(int pos, out int start, out int len)
        {
            int docLen = Editor.TextLength;
            string txt = Editor.Text;
            int p = Math.Max(0, Math.Min(docLen - 1, pos > 0 ? pos - 1 : 0));
            while (p > 0 && char.IsWhiteSpace(txt[p])) p--;
            int s = Editor.WordStartPosition(p, true);
            int e = Editor.WordEndPosition(p, true);
            if (e > s)
            {
                start = s; len = e - s; return true;
            }
            start = p; len = 1; return true;
        }

        private static IEnumerable<MetadataReference> GetBasicMetadataReferences()
        {
            var assemblies = new[] {
                typeof(object).Assembly,
                typeof(Console).Assembly,
                typeof(Enumerable).Assembly,
                typeof(List<>).Assembly,
                typeof(Task).Assembly,
                typeof(System.Runtime.GCSettings).Assembly
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<MetadataReference>();
            foreach (var asm in assemblies)
            {
                try
                {
                    var path = asm.Location;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path) && seen.Add(path))
                        list.Add(MetadataReference.CreateFromFile(path));
                }
                catch { }
            }
            return list;
        }

        private void ApplyLightTheme()
        {
            _currentTheme = EditorTheme.Light;
            // Grundstil (Visual Studio Light / VS Code Light+ nahe)
            Editor.StyleResetDefault();
            Editor.Styles[Style.Default].Font = "Cascadia Code";
            Editor.Styles[Style.Default].Size = 10;
            Editor.Styles[Style.Default].BackColor = Color.White;                // Editor Hintergrund
            Editor.Styles[Style.Default].ForeColor = Color.Black;                // Standard Text
            Editor.StyleClearAll();
            Editor.CaretForeColor = Color.Black;
            Editor.SetSelectionBackColor(true, Color.FromArgb(0xD7, 0xE4, 0xF2)); // Standard VS Light Selektionsblau ähnlich
            Editor.WhitespaceSize = 2;
            Editor.ViewWhitespace = WhitespaceMode.Invisible;

            // Brace Highlight (angepasst an VS Light – leicht gelblicher Hintergrund)
            Editor.Styles[Style.BraceLight].ForeColor = Color.Black;
            Editor.Styles[Style.BraceLight].BackColor = Color.FromArgb(0xFF, 0xF4, 0xC1);
            Editor.Styles[Style.BraceBad].ForeColor = Color.White;
            Editor.Styles[Style.BraceBad].BackColor = Color.FromArgb(0xE5, 0x51, 0x51);

            // Folding Marker Farben (neutral grau wie VS)
            var foldFore = Color.FromArgb(0x80, 0x80, 0x80);
            var foldBack = foldFore;
            for (int i = Marker.FolderEnd; i <= Marker.FolderOpenMid; i++)
            {
                Editor.Markers[i].SetForeColor(foldFore);
                Editor.Markers[i].SetBackColor(foldBack);
            }

            // Visual Studio Light / VS Code Light+ typische Farben:
            // Keywords: #0000FF
            // Strings: #A31515
            // Comments: #008000
            // Numbers: #098658
            // Method: #795E26
            // Types (Class/Struct/Interface/Enum): #267F99 (annähernd #2B91AF aus altem VS; etwas entsättigt für moderne Light Themes)
            // Property: #001080
            // Field: Standard Schwarz

            Color vsKeyword = Color.FromArgb(0x00, 0x00, 0xFF);   // Blau
            Color vsString = Color.FromArgb(0xA3, 0x15, 0x15);    // Dunkelrot
            Color vsComment = Color.FromArgb(0x00, 0x80, 0x00);   // Grün
            Color vsNumber = Color.FromArgb(0x09, 0x86, 0x58);    // Grünlich
            Color vsMethod = Color.FromArgb(0x79, 0x5E, 0x26);    // Braun
            Color vsType = Color.FromArgb(0x26, 0x7F, 0x99);      // Cyan / Type
            Color vsProperty = Color.FromArgb(0x00, 0x10, 0x80);  // Dunkelblau

            // Errors (bleibt Rot)
            Editor.Indicators[0].ForeColor = Color.Red;

            // Methoden
            Editor.Indicators[2].ForeColor = vsMethod;
            // Klassen
            Editor.Indicators[3].ForeColor = vsType;
            // Interfaces
            Editor.Indicators[4].ForeColor = vsType;
            // Structs
            Editor.Indicators[5].ForeColor = vsType;
            // Enums
            Editor.Indicators[6].ForeColor = vsType;
            // Delegates (wie Methoden leicht abheben)
            Editor.Indicators[7].ForeColor = vsMethod;
            // Properties
            Editor.Indicators[8].ForeColor = vsProperty;
            // Fields
            Editor.Indicators[9].ForeColor = Color.Black;
            // Keywords
            Editor.Indicators[10].ForeColor = vsKeyword;
            // Numbers
            Editor.Indicators[11].ForeColor = vsNumber;
            // Strings
            Editor.Indicators[12].ForeColor = vsString;
            // Comments
            Editor.Indicators[13].ForeColor = vsComment;

            // Caret Line
            Editor.CaretLineVisible = true;
            Editor.CaretLineBackColor = Color.FromArgb(0xF3, 0xF9, 0xFF);

            // Line Numbers / Folding Ränder
            Editor.Styles[Style.LineNumber].BackColor = Color.White;
            Editor.SetFoldMarginColor(true, Color.White);
            Editor.SetFoldMarginHighlightColor(true, Color.White);
            InitializeFolding();

            // Autocomplete Farben
            Editor.AutocompleteListBackColor = Color.White;
            Editor.AutocompleteListTextColor = Color.Black;
        }
        private void ApplyDarkTheme()
        {
            _currentTheme = EditorTheme.Dark;
            // Grundstil (Visual Studio Dark / VS Code Dark+)
            Editor.StyleResetDefault();
            Editor.Styles[Style.Default].Font = "Cascadia Code";
            Editor.Styles[Style.Default].Size = 10;
            Editor.Styles[Style.Default].BackColor = Color.FromArgb(0x1E, 0x1E, 0x1E);          // #1E1E1E
            Editor.Styles[Style.Default].ForeColor = Color.FromArgb(0xD4, 0xD4, 0xD4);          // Standard Text
            Editor.StyleClearAll();
            Editor.CaretForeColor = Color.White;
            Editor.SetSelectionBackColor(true, Color.FromArgb(0x26, 0x4F, 0x78));               // Auswahlblau dunkel
            Editor.WhitespaceSize = 2;
            Editor.ViewWhitespace = WhitespaceMode.Invisible;

            // Brace Highlight (VS Dark ähnlich)
            Editor.Styles[Style.BraceLight].ForeColor = Color.FromArgb(0xFF, 0xC0, 0x40);
            Editor.Styles[Style.BraceLight].BackColor = Color.FromArgb(0x33, 0x33, 0x33);
            Editor.Styles[Style.BraceBad].ForeColor = Color.White;
            Editor.Styles[Style.BraceBad].BackColor = Color.FromArgb(0x90, 0x2B, 0x2B);

            // Folding Marker (leicht kontrastreich)
            var foldFore = Color.FromArgb(0xAA, 0xAA, 0xAA);
            var foldBack = Color.FromArgb(0x2D, 0x2D, 0x2D);
            for (int i = Marker.FolderEnd; i <= Marker.FolderOpenMid; i++)
            {
                Editor.Markers[i].SetForeColor(foldFore);
                Editor.Markers[i].SetBackColor(foldBack);
            }

            // VS Dark / VS Code Dark+ Referenzfarben:
            // Keyword: #569CD6
            // String: #CE9178
            // Comment: #6A9955
            // Number: #B5CEA8
            // Method: #DCDCAA
            // Class: #4EC9B0
            // Interface: #B8D7A3
            // Struct: #86C691
            // Enum: #B8D7A3
            // Delegate: #DCDCAA (wie Method)
            // Property: #9CDCFE
            // Field: #D4D4D4 (Standard)

            Color vsDarkKeyword = Color.FromArgb(0x56, 0x9C, 0xD6);
            Color vsDarkString = Color.FromArgb(0xCE, 0x91, 0x78);
            Color vsDarkComment = Color.FromArgb(0x6A, 0x99, 0x55);
            Color vsDarkNumber = Color.FromArgb(0xB5, 0xCE, 0xA8);
            Color vsDarkMethod = Color.FromArgb(0xDC, 0xDC, 0xAA);
            Color vsDarkClass = Color.FromArgb(0x4E, 0xC9, 0xB0);
            Color vsDarkInterface = Color.FromArgb(0xB8, 0xD7, 0xA3);
            Color vsDarkStruct = Color.FromArgb(0x86, 0xC6, 0x91);
            Color vsDarkEnum = Color.FromArgb(0xB8, 0xD7, 0xA3);
            Color vsDarkDelegate = vsDarkMethod;
            Color vsDarkProperty = Color.FromArgb(0x9C, 0xDC, 0xFE);
            Color vsDarkField = Color.FromArgb(0xD4, 0xD4, 0xD4);

            // Errors
            Editor.Indicators[0].ForeColor = Color.FromArgb(0xF4, 0x43, 0x36);
            // Methoden
            Editor.Indicators[2].ForeColor = vsDarkMethod;
            // Klassen
            Editor.Indicators[3].ForeColor = vsDarkClass;
            // Interfaces
            Editor.Indicators[4].ForeColor = vsDarkInterface;
            // Structs
            Editor.Indicators[5].ForeColor = vsDarkStruct;
            // Enums
            Editor.Indicators[6].ForeColor = vsDarkEnum;
            // Delegates
            Editor.Indicators[7].ForeColor = vsDarkDelegate;
            // Properties
            Editor.Indicators[8].ForeColor = vsDarkProperty;
            // Fields
            Editor.Indicators[9].ForeColor = vsDarkField;
            // Keywords
            Editor.Indicators[10].ForeColor = vsDarkKeyword;
            // Numbers
            Editor.Indicators[11].ForeColor = vsDarkNumber;
            // Strings
            Editor.Indicators[12].ForeColor = vsDarkString;
            // Comments
            Editor.Indicators[13].ForeColor = vsDarkComment;

            Editor.CaretLineVisible = true;
            Editor.CaretLineBackColor = Color.FromArgb(0x2A, 0x2A, 0x2A);

            if (_searchBar.Visible) _searchBar.DarkTheme();

            // Line Numbers & Folding
            Editor.Styles[Style.LineNumber].BackColor = Color.Black;
            Editor.SetFoldMarginColor(true, Color.Black);
            Editor.SetFoldMarginHighlightColor(true, Color.Black);
            InitializeFolding();

            // Autocomplete
            Editor.AutocompleteListBackColor = Color.FromArgb(0x25, 0x25, 0x25);
            Editor.AutocompleteListTextColor = Color.FromArgb(0xD4, 0xD4, 0xD4);
        }
        public void ToggleTheme()
        {
            if (_currentTheme == EditorTheme.Light) ApplyDarkTheme(); else ApplyLightTheme();
            RefreshSemanticOverlaysAsync();
            if (_currentTheme == EditorTheme.Dark) _searchBar.DarkTheme(); else _searchBar.LightTheme();
            if (_currentTheme == EditorTheme.Dark) _replaceBar?.DarkTheme(); else _replaceBar?.LightTheme();
        }

        // ==== Folding Helpers (clean implementation) ====
        private List<(int openLine, int closeLine, int openPos, int closePos)> GetBlocksContainingCaret()
        {
            var list = new List<(int openLine, int closeLine, int openPos, int closePos)>();
            if (Editor.TextLength == 0) return list;
            int caret = Editor.CurrentPosition;
            var stack = new Stack<int>();
            for (int pos = 0; pos < Editor.TextLength; pos++)
            {
                int ch = Editor.GetCharAt(pos);
                if (ch == '{') stack.Push(pos);
                else if (ch == '}' && stack.Count > 0)
                {
                    int openPos = stack.Pop();
                    int closePos = pos;
                    if (openPos <= caret && caret <= closePos)
                        list.Add((Editor.LineFromPosition(openPos), Editor.LineFromPosition(closePos), openPos, closePos));
                }
            }
            list.Sort((a, b) => (a.closePos - a.openPos).CompareTo(b.closePos - b.openPos));
            return list;
        }

        private class BraceBlock
        {
            public int OpenPos;
            public int ClosePos;
            public int OpenLine;
            public int CloseLine;
            public List<BraceBlock> Children = new();
            public BraceBlock? Parent; // NEU
            public bool Contains(int pos) => OpenPos <= pos && pos <= ClosePos;
        }

        private List<BraceBlock> BuildBraceForest()
        {
            var forest = new List<BraceBlock>();
            var stack = new Stack<BraceBlock>();
            for (int pos = 0; pos < Editor.TextLength; pos++)
            {
                int ch = Editor.GetCharAt(pos);
                if (ch == '{')
                {
                    var blk = new BraceBlock { OpenPos = pos, OpenLine = Editor.LineFromPosition(pos) };
                    if (stack.Count == 0) forest.Add(blk); else { var parent = stack.Peek(); parent.Children.Add(blk); blk.Parent = parent; }
                    stack.Push(blk);
                }
                else if (ch == '}' && stack.Count > 0)
                {
                    var blk = stack.Pop();
                    blk.ClosePos = pos;
                    blk.CloseLine = Editor.LineFromPosition(pos);
                }
            }
            forest = forest.Where(b => b.ClosePos > b.OpenPos).ToList();

            // Filter: entferne Auto-Property Accessor-Blöcke (z.B. { get; set; }) damit Methoden als direkte Kinder erkannt werden
            bool IsAccessorBlock(BraceBlock b)
            {
                if (b.OpenLine != b.CloseLine) return false; // nur einzeilige
                int innerLen = b.ClosePos - b.OpenPos - 1;
                if (innerLen <= 0) return false;
                string inner = Editor.GetTextRange(b.OpenPos + 1, innerLen);
                // Nur Schlüsselwörter get/set/init ; und evtl. Whitespace
                if (System.Text.RegularExpressions.Regex.IsMatch(inner, @"^\s*(?:get|set|init);(?:\s*(?:get|set|init);)*\s*$")) return true;
                return false;
            }
            void Prune(List<BraceBlock> list)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var b = list[i];
                    if (IsAccessorBlock(b)) { list.RemoveAt(i); continue; }
                    Prune(b.Children);
                }
            }
            Prune(forest);
            return forest;
        }

        private BraceBlock? FindDeepestContaining(BraceBlock blk, int caret)
        {
            if (!blk.Contains(caret)) return null;
            foreach (var child in blk.Children)
            {
                var hit = FindDeepestContaining(child, caret);
                if (hit != null) return hit;
            }
            return blk;
        }

        private ((int openLine, int closeLine, int openPos, int closePos)? parent, List<(int openLine, int closeLine, int openPos, int closePos)> directChildren) GetParentAndDirectChildren()
        {
            var forest = BuildBraceForest();
            int caret = Editor.CurrentPosition;
            BraceBlock? deepest = null;
            foreach (var root in forest)
            {
                var hit = FindDeepestContaining(root, caret);
                if (hit != null)
                {
                    if (deepest == null || (hit.OpenPos >= deepest.OpenPos && hit.ClosePos <= deepest.ClosePos)) deepest = hit;
                }
            }
            if (deepest == null) return (null, new());
            // Heuristik: Wenn wir in einem Block ohne Geschwister (oder mit Parent der viele Kinder hat) und der Block klein ist (z.B. if/loop innerhalb einer Methode), wähle einen höheren Block mit mehreren Kindern (z.B. Methoden innerhalb Klasse)
            BraceBlock chosen = deepest;
            bool IsSmall(BraceBlock b) => (b.CloseLine - b.OpenLine) < 3; // sehr kleiner Block
            if (chosen.Parent != null)
            {
                // Wenn der Parent >1 Kinder hat und chosen entweder klein ist oder Parent deutlich größer ist -> Parent benutzen
                if (chosen.Parent.Children.Count > 1 && (IsSmall(chosen) || (chosen.Parent.CloseLine - chosen.Parent.OpenLine) > (chosen.CloseLine - chosen.OpenLine) * 2))
                {
                    chosen = chosen.Parent;
                }
                else
                {
                    // Eine Ebene höher weiter gehen bis wir einen Block mit >1 Kindern finden (Klassenblock) falls aktueller nur genau ein Child enthält
                    var ascend = chosen;
                    while (ascend.Parent != null && ascend.Parent.Children.Count <= 1)
                        ascend = ascend.Parent;
                    if (ascend.Parent != null && ascend.Parent.Children.Count > 1)
                        chosen = ascend.Parent;
                }
            }
            var resultChildren = chosen.Children
                .Where(c => c.ClosePos > c.OpenPos)
                .Select(c => (c.OpenLine, c.CloseLine, c.OpenPos, c.ClosePos))
                .ToList();
            return ((chosen.OpenLine, chosen.CloseLine, chosen.OpenPos, chosen.ClosePos), resultChildren);
        }

        private List<(int openLine, int closeLine, int openPos, int closePos)> GetAllBraceBlocks()
        {
            var forest = BuildBraceForest();
            var flat = new List<(int, int, int, int)>();
            void Walk(BraceBlock b)
            {
                flat.Add((b.OpenLine, b.CloseLine, b.OpenPos, b.ClosePos));
                foreach (var c in b.Children) Walk(c);
            }
            foreach (var r in forest) Walk(r);
            return flat;
        }

        private void CollapseCurrentBraceBlock()
        {
            var blocks = GetBlocksContainingCaret();
            if (blocks.Count == 0) return;
            var (openLine, _, _, _) = blocks[0];
            if (!LineIsCollapsed(Editor, openLine)) Editor.Lines[openLine].ToggleFold();
        }

        private void ExpandCurrentBraceBlock()
        {
            var blocks = GetBlocksContainingCaret();
            if (blocks.Count == 0) return;
            var (openLine, _, _, _) = blocks[0];
            if (LineIsCollapsed(Editor, openLine)) Editor.Lines[openLine].ToggleFold();
        }

        private void CollapseAllInnerBlocksExceptOuter()
        {
            var (parent, directChildren) = GetParentAndDirectChildren();
            if (parent == null || directChildren.Count == 0) return;
            foreach (var b in directChildren)
                if (!LineIsCollapsed(Editor, b.openLine)) Editor.Lines[b.openLine].ToggleFold();
        }

        private void ExpandAllBlocksAtCaret()
        {
            var (parent, directChildren) = GetParentAndDirectChildren();
            if (parent == null) return;
            foreach (var b in directChildren)
                if (LineIsCollapsed(Editor, b.openLine)) Editor.Lines[b.openLine].ToggleFold();
        }

        // Optionale gezielte Expand-Funktion nur für direkte Kinder (falls später benötigt)
        private void ExpandInnerBlocksOnly()
        {
            var (parent, directChildren) = GetParentAndDirectChildren();
            if (parent == null || directChildren.Count == 0) return;
            foreach (var b in directChildren)
                if (LineIsCollapsed(Editor, b.openLine)) Editor.Lines[b.openLine].ToggleFold();
        }

        private static bool LineIsCollapsed(Scintilla sci, int headerLine)
        {
            if (headerLine + 1 >= sci.Lines.Count) return false;
            return !sci.Lines[headerLine + 1].Visible;
        }

        private void InitEditorContextMenu()
        {
            var cms = new ContextMenuStrip();

            var miGoto = new ToolStripMenuItem("Go To Definition (F12)");
            miGoto.Click += async (_, __) => await GoToDefinitionAsync();
            cms.Items.Add(miGoto);

            var miRename = new ToolStripMenuItem("Rename...");
            miRename.Click += async (_, __) => await RenameSymbolAsync();
            cms.Items.Add(miRename);

            cms.Items.Add(new ToolStripSeparator());

            var miCollapse = new ToolStripMenuItem("Collapse to Definition");
            miCollapse.Click += (_, __) => CollapseAllInnerBlocksExceptOuter();
            cms.Items.Add(miCollapse);

            var miExpand = new ToolStripMenuItem("Expand All");
            miExpand.Click += (_, __) => ExpandAllBlocksAtCaret();
            cms.Items.Add(miExpand);

            Editor.ContextMenuStrip = cms;
        }

        // ================= Signature Help =================
        private async Task<bool> TrySignatureHelpAsync(bool updateOnly = false)
        {
            if (_currentFile == null || !_roslyn.IsProjectLoaded)
            {
                if (!updateOnly) Editor.CallTipCancel();
                return false;
            }
            int pos = Math.Max(0, Editor.CurrentPosition);
            await _roslyn.UpdateOpenDocumentAsync(_currentFile, Editor.Text);
            var doc = FindDocument(_currentFile);
            if (doc == null) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            var tree = await doc.GetSyntaxTreeAsync().ConfigureAwait(false);
            if (tree == null) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            var root = await tree.GetRootAsync().ConfigureAwait(false);
            var token = root.FindToken(Math.Max(0, pos - 1));
            var node = token.Parent;
            while (node != null)
            {
                if (node is InvocationExpressionSyntax inv && inv.ArgumentList != null)
                    return await ShowSignatureForInvocationAsync(inv, doc, pos, updateOnly);
                if (node is ObjectCreationExpressionSyntax obj && obj.ArgumentList != null)
                    return await ShowSignatureForCreationAsync(obj, doc, pos, updateOnly);
                node = node.Parent;
            }
            if (!updateOnly) Editor.CallTipCancel();
            return false;
        }
        private int GetArgumentIndex(ArgumentListSyntax list, int caretPos)
        {
            int idx = 0;
            foreach (var a in list.Arguments)
            {
                if (caretPos > a.FullSpan.Start) idx++; else break;
            }
            if (idx > 0 && idx == list.Arguments.Count && caretPos <= list.CloseParenToken.FullSpan.Start)
                idx--; // Cursor direkt hinter letztem Argument
            return Math.Max(0, idx);
        }
        private async Task<bool> ShowSignatureForInvocationAsync(InvocationExpressionSyntax inv, RoslynDocument doc, int caretPos, bool updateOnly)
        {
            var model = await doc.GetSemanticModelAsync().ConfigureAwait(false);
            if (model == null) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            var info = model.GetSymbolInfo(inv);
            var methodGroup = info.Symbol != null ? new[] { info.Symbol } : (info.CandidateSymbols.IsDefaultOrEmpty ? Array.Empty<ISymbol>() : info.CandidateSymbols.ToArray());
            var methods = methodGroup.OfType<IMethodSymbol>().ToArray();
            if (methods.Length == 0)
            {
                var exprType = model.GetTypeInfo(inv.Expression).Type as INamedTypeSymbol;
                if (exprType != null)
                {
                    var name = inv.Expression switch
                    {
                        MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        _ => null
                    };
                    if (!string.IsNullOrEmpty(name))
                        methods = exprType.GetMembers(name).OfType<IMethodSymbol>().ToArray();
                }
            }
            if (methods.Length == 0) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            int argIndex = inv.ArgumentList != null ? GetArgumentIndex(inv.ArgumentList, caretPos) : 0;
            return ShowSignatureCallTip(methods[0].ContainingType, methods, argIndex, updateOnly);
        }
        private async Task<bool> ShowSignatureForCreationAsync(ObjectCreationExpressionSyntax obj, RoslynDocument doc, int caretPos, bool updateOnly)
        {
            var model = await doc.GetSemanticModelAsync().ConfigureAwait(false);
            if (model == null) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            var type = model.GetTypeInfo(obj).Type as INamedTypeSymbol ?? model.GetSymbolInfo(obj.Type).Symbol as INamedTypeSymbol;
            if (type == null) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            var ctors = type.InstanceConstructors.Where(c => !c.IsStatic).OrderBy(c => c.Parameters.Length).ToArray();
            if (ctors.Length == 0) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            int argIndex = GetArgumentIndex(obj.ArgumentList!, caretPos);
            return ShowSignatureCallTip(type, ctors, argIndex, updateOnly);
        }
        private bool ShowSignatureCallTip(INamedTypeSymbol containerType, IEnumerable<IMethodSymbol> overloads, int argIndex, bool updateOnly)
        {
            var ordered = overloads.OrderBy(m => m.Parameters.Length).ToList();
            if (ordered.Count == 0) { if (!updateOnly) Editor.CallTipCancel(); return false; }
            var best = ordered.FirstOrDefault(m => m.Parameters.Length > argIndex) ?? ordered.First();
            var lines = new List<string>();
            var highlight = (start: -1, length: 0);
            int cumulative = 0;
            foreach (var m in ordered.Take(12))
            {
                var typeName = containerType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                var namePart = m.MethodKind == MethodKind.Constructor ? typeName : typeName + "." + m.Name;
                var paramPieces = new List<string>();
                int highlightStartInLine = -1; int highlightLen = 0;
                for (int i = 0; i < m.Parameters.Length; i++)
                {
                    var p = m.Parameters[i];
                    string piece = p.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                    if (m.Equals(best) && i == argIndex)
                    {
                        highlightStartInLine = string.Join(", ", paramPieces).Length + (paramPieces.Count > 0 ? 2 : 0);
                        highlightLen = piece.Length;
                    }
                    paramPieces.Add(piece);
                }
                string line = namePart + "(" + string.Join(", ", paramPieces) + ")";
                lines.Add(line);
                if (highlightStartInLine >= 0)
                {
                    highlight.start = cumulative + namePart.Length + 1 + highlightStartInLine; // +1 for '('
                    highlight.length = highlightLen;
                }
                cumulative += line.Length + 1; // +1 newline
            }
            string text = string.Join("\n", lines);
            if (!Editor.CallTipActive)
                Editor.CallTipShow(Editor.CurrentPosition, text);
            else
            {
                Editor.CallTipCancel();
                Editor.CallTipShow(Editor.CurrentPosition, text);
            }
            if (highlight.start >= 0 && highlight.length > 0)
            {
                try { Editor.CallTipSetHlt(highlight.start, highlight.start + highlight.length); } catch { }
            }
            return true;
        }
        // ================= End Signature Help =================

        private void CommentSelection()
        {
            int selStart = Editor.SelectionStart;
            int selEnd = Editor.SelectionEnd;
            if (selEnd < selStart) (selStart, selEnd) = (selEnd, selStart);
            if (selStart == selEnd)
            {
                // keine Selektion -> aktuelle Zeile
                int line = Editor.LineFromPosition(selStart);
                selStart = Editor.Lines[line].Position;
                selEnd = Editor.Lines[line].EndPosition;
            }
            int startLine = Editor.LineFromPosition(selStart);
            int endLine = Editor.LineFromPosition(Math.Max(selEnd - 1, selStart));
            Editor.BeginUndoAction();
            try
            {
                int delta = 0;
                for (int line = startLine; line <= endLine; line++)
                {
                    int lineStart = Editor.Lines[line].Position;
                    int lineEnd = Editor.Lines[line].EndPosition; // inkl. \r\n vor letztem char
                    // Finde erste nicht-Whitespace Position
                    int p = lineStart;
                    while (p < lineEnd)
                    {
                        int ch = Editor.GetCharAt(p);
                        if (ch != ' ' && ch != '\t') break;
                        p++;
                    }
                    if (p >= lineEnd) continue; // leere / whitespace-only Zeile
                    // Prüfen ob bereits // vorhanden
                    bool already = p + 1 < lineEnd && Editor.GetCharAt(p) == '/' && Editor.GetCharAt(p + 1) == '/';
                    if (already) continue;
                    Editor.InsertText(p, "//");
                    if (line == startLine) selStart += 2; // Cursor verschiebt sich nach Einfügung vor Start
                    selEnd += 2;
                    delta += 2;
                }
                // Auswahl erneut setzen (optional beibehalten)
                Editor.SetSelection(selEnd, selStart); // ScintillaNET erwartet anchor/caret; Umkehren damit Selektion gleich bleibt
            }
            finally { Editor.EndUndoAction(); }
        }
        private void UncommentSelection()
        {
            int selStart = Editor.SelectionStart;
            int selEnd = Editor.SelectionEnd;
            if (selEnd < selStart) (selStart, selEnd) = (selEnd, selStart);
            if (selStart == selEnd)
            {
                int line = Editor.LineFromPosition(selStart);
                selStart = Editor.Lines[line].Position;
                selEnd = Editor.Lines[line].EndPosition;
            }
            int startLine = Editor.LineFromPosition(selStart);
            int endLine = Editor.LineFromPosition(Math.Max(selEnd - 1, selStart));
            Editor.BeginUndoAction();
            try
            {
                for (int line = startLine; line <= endLine; line++)
                {
                    int lineStart = Editor.Lines[line].Position;
                    int lineEnd = Editor.Lines[line].EndPosition;
                    int p = lineStart;
                    while (p < lineEnd)
                    {
                        int ch = Editor.GetCharAt(p);
                        if (ch != ' ' && ch != '\t') break;
                        p++;
                    }
                    if (p + 1 >= lineEnd) continue;
                    if (Editor.GetCharAt(p) == '/' && Editor.GetCharAt(p + 1) == '/')
 {
                                               Editor.DeleteRange(p, 2);
                        if (p < selStart) selStart = Math.Max(lineStart, selStart - 2);
                        selEnd = Math.Max(selStart, selEnd - 2);
                    }
                }
                Editor.SetSelection(selEnd, selStart);
            }
            finally { Editor.EndUndoAction(); }
        }

        // Verschiebe Suchmethoden weiter nach oben damit sie vor erster Verwendung vorhanden sind
        private void ExecuteSearch(bool next)
        {
            if (_searchBar == null) return;
            var pattern = _searchBar.SearchText;
            if (string.IsNullOrWhiteSpace(pattern)) return;

            // Reset state when pattern or scope changed
            if (_searchBar.Scope == SearchScope.Project)
            {
                if (!string.Equals(pattern, _projectSearchPatternCache, StringComparison.Ordinal))
                {
                    _projectSearchPatternCache = pattern;
                    _projectSearchFileCache = null;
                    _projectSearchCurrentFileIndex = -1;
                    _lastSearchPos = -1;
                }
                SearchProjectSequential(pattern, next);
            }
            else // Document
            {
                _projectSearchPatternCache = null;
                _projectSearchFileCache = null;
                SearchInDocument(pattern, next);
            }
        }
        private void SearchInDocument(string pattern, bool next)
        {
            var text = Editor.Text;
            int startPos = Editor.SelectionEnd;
            if (!next) _lastSearchPos = -1;
            int searchFrom = _lastSearchPos >= 0 ? _lastSearchPos + 1 : startPos;
            if (searchFrom >= text.Length) searchFrom = 0;
            int idx = text.IndexOf(pattern, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 && searchFrom > 0) idx = text.IndexOf(pattern, 0, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                _lastSearchPos = idx;
                Editor.SetSelection(idx + pattern.Length, idx);
                Editor.ScrollCaret();
            }
        }
        private void SearchProjectSequential(string pattern, bool next)
        {
            if (string.IsNullOrEmpty(_projectRoot)) { SearchInDocument(pattern, next); return; }
            if (_projectSearchFileCache == null)
            {
                _projectSearchFileCache = Directory.GetFiles(_projectRoot, "*.cs", SearchOption.AllDirectories);
                Array.Sort(_projectSearchFileCache, StringComparer.OrdinalIgnoreCase);
                _projectSearchCurrentFileIndex = _projectSearchFileCache.ToList().FindIndex(f => string.Equals(f, _currentFile, StringComparison.OrdinalIgnoreCase));
                if (_projectSearchCurrentFileIndex < 0) _projectSearchCurrentFileIndex = 0;
                _lastSearchPos = -1;
            }
            if (_projectSearchCurrentFileIndex >= _projectSearchFileCache.Length) _projectSearchCurrentFileIndex = 0;
            var currentFile = _projectSearchFileCache[_projectSearchCurrentFileIndex];
            if (!string.Equals(currentFile, _currentFile, StringComparison.OrdinalIgnoreCase))
            {
                OpenFile(currentFile);
                SelectProjectTreeNodeByPath(currentFile);
                _lastSearchPos = -1;
            }
            var text = Editor.Text;
            int startFrom = _lastSearchPos + 1;
            if (startFrom < 0) startFrom = 0;
            int idx = startFrom < text.Length ? text.IndexOf(pattern, startFrom, StringComparison.OrdinalIgnoreCase) : -1;
            if (idx < 0 && startFrom > 0)
                idx = text.IndexOf(pattern, 0, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                _lastSearchPos = idx;
                Editor.SetSelection(idx + pattern.Length, idx);
                Editor.ScrollCaret();
                return;
            }
            for (int advance = 1; advance <= _projectSearchFileCache.Length; advance++)
            {
                int nextFileIndex = (_projectSearchCurrentFileIndex + advance) % _projectSearchFileCache.Length;
                var file = _projectSearchFileCache[nextFileIndex];
                try
                {
                    var content = File.ReadAllText(file);
                    int hit = content.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
                    if (hit >= 0)
                    {
                        _projectSearchCurrentFileIndex = nextFileIndex;
                        OpenFile(file);
                        SelectProjectTreeNodeByPath(file);
                        _lastSearchPos = hit;
                        Editor.SetSelection(hit + pattern.Length, hit);
                        Editor.ScrollCaret();
                        return;
                    }
                }
                catch { }
            }
        }

        private void ShowSearchBar()
        {
            if(_currentTheme == EditorTheme.Dark) _searchBar.DarkTheme(); else _searchBar.LightTheme();

            if (_replaceBar.Visible) _replaceBar.Visible = false;
            PositionSearchBar();
            if (!_searchBar.Visible) _searchBar.Visible = true;
            _searchBar.ClearAndFocus();
        }
        private void ShowReplaceBar()
        {
            if(_currentTheme == EditorTheme.Dark) _replaceBar.DarkTheme(); else _replaceBar.LightTheme();

            // Nur ReplaceBar anzeigen (SearchBar ausblenden)
            if (_searchBar.Visible) _searchBar.Visible = false;
            if (!_replaceBar.Visible) _replaceBar.Visible = true;
            PositionSearchBar();
            // Falls vorher im Editor etwas selektiert war, initialisiere Find-Text
            if (Editor.SelectionStart != Editor.SelectionEnd)
            {
                int len = Editor.SelectionEnd - Editor.SelectionStart;
                string sel = Editor.GetTextRange(Editor.SelectionStart, len);
                if (!string.IsNullOrWhiteSpace(sel) && !sel.Contains('\n')) _replaceBar.SetFindText(sel);
            }
            _replaceBar.FocusFind();
        }

        // Re-implementierte Replace-Methoden (endgültige Version) und TreeNode Auswahl
        private void ReplaceFindNext()
        {
            if (!_replaceBar.Visible) return;
            string pattern = _replaceBar.FindText;
            if (string.IsNullOrEmpty(pattern)) return;
            if (_replaceBar.Scope == ReplaceScope.Project)
            {
                ReplaceProjectFindNextInternal(pattern);
                return;
            }
            // Document / Selection scope: normale Dokument-Suche
            int start = Editor.SelectionEnd;
            string text = Editor.Text;
            int idx = text.IndexOf(pattern, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 && start > 0)
                idx = text.IndexOf(pattern, 0, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                Editor.SetSelection(idx + pattern.Length, idx);
                Editor.ScrollCaret();
            }
        }
        private void ReplaceSingle()
        {
            if (!_replaceBar.Visible) return;
            string find = _replaceBar.FindText;
            string repl = _replaceBar.ReplaceText ?? string.Empty;
            if (string.IsNullOrEmpty(find)) return;

            int selLen = Editor.SelectionEnd - Editor.SelectionStart;
            bool selectionMatches = false;
            if (selLen > 0)
            {
                string sel = Editor.GetTextRange(Editor.SelectionStart, selLen); // length statt Endposition
                selectionMatches = string.Equals(sel, find, StringComparison.OrdinalIgnoreCase);
            }
            if (!selectionMatches)
            {
                ReplaceFindNext();
                selLen = Editor.SelectionEnd - Editor.SelectionStart;
                if (selLen > 0)
                {
                    string sel = Editor.GetTextRange(Editor.SelectionStart, selLen); // length statt Endposition
                    selectionMatches = string.Equals(sel, find, StringComparison.OrdinalIgnoreCase);
                }
            }
            if (selectionMatches)
            {
                Editor.ReplaceSelection(repl);
                ReplaceFindNext();
            }
        }
        private void ReplaceAll()
        {
            if (!_replaceBar.Visible) return;
            string find = _replaceBar.FindText;
            string repl = _replaceBar.ReplaceText ?? string.Empty;
            if (string.IsNullOrEmpty(find)) return;
            switch (_replaceBar.Scope)
            {
                case ReplaceScope.Selection:
                    if (Editor.SelectionStart == Editor.SelectionEnd) return;
                    int start = Editor.SelectionStart;
                    int len = Editor.SelectionEnd - start;
                    string sel = Editor.GetTextRange(start, len);
                    string replacedSel = ReplaceAllOccurrences(sel, find, repl);
                    if (!ReferenceEquals(sel, replacedSel))
                    {
                        Editor.TargetStart = start;
                        Editor.TargetEnd = start + len;
                        Editor.ReplaceSelection(replacedSel);
                        Editor.SetSelection(start + replacedSel.Length, start);
                    }
                    break;
                case ReplaceScope.Document:
                    string doc = Editor.Text;
                    string replacedDoc = ReplaceAllOccurrences(doc, find, repl);
                    if (!ReferenceEquals(doc, replacedDoc))
                    {
                        int caret = Editor.CurrentPosition;
                        Editor.Text = replacedDoc;
                        Editor.GotoPosition(Math.Min(caret, Editor.TextLength));
                    }
                    break;
                case ReplaceScope.Project:
                    if (string.IsNullOrEmpty(_projectRoot)) { ReplaceAllOccurrences(Editor.Text, find, repl); return; }
                    var files = Directory.GetFiles(_projectRoot, "*.cs", SearchOption.AllDirectories);
                    foreach (var file in files)
                    {
                        try
                        {
                            string content = File.ReadAllText(file);
                            string replaced = ReplaceAllOccurrences(content, find, repl);
                            if (!ReferenceEquals(content, replaced))
                            {
                                File.WriteAllText(file, replaced);
                                if (string.Equals(file, _currentFile, StringComparison.OrdinalIgnoreCase))
                                {
                                    int caret = Editor.CurrentPosition;
                                    Editor.Text = replaced;
                                    Editor.GotoPosition(Math.Min(caret, Editor.TextLength));
                                    SelectProjectTreeNodeByPath(file);
                                }
                            }
                        }
                        catch { }
                    }
                    // Reset Replace-Project Cache damit weitere ReplaceFindNext korrekt startet
                    _replaceProjectPatternCache = null;
                    _replaceProjectFileCache = null;
                    _replaceProjectCurrentFileIndex = -1;
                    _replaceProjectLastPos = -1;
                    break;
            }
        }
        private void SelectProjectTreeNodeByPath(string filePath)
        {
            if (ProjectTree == null) return;
            TreeNode? found = null;
            foreach (TreeNode root in ProjectTree.Nodes)
            {
                found = FindNodeRecursive(root, filePath);
                if (found != null) break;
            }
            if (found != null)
            {
                ProjectTree.SelectedNode = found;
                found.EnsureVisible();
            }
        }

        // --- Scintilla Events ---
        private void Scintilla_CharAdded(object sender, CharAddedEventArgs e)
        {

        }

        // DEBUGGING ONLY - alle 100ms Vollständiges Reload des Dokuments
        // private async void Scintilla_UpdateUI(object sender, UpdateUIEventArgs e) { await Task.Delay(100); await PushBufferToRoslynAsync(); }

        private void PositionSearchBar()
        {
            if (_searchBar == null || Editor == null) return;
            var editorLocation = Editor.PointToScreen(Point.Empty);
            var formLocation = this.PointToScreen(Point.Empty);
            int editorRight = editorLocation.X - formLocation.X + Editor.Width;
            int editorTop = editorLocation.Y - formLocation.Y;
            _searchBar.Location = new Point(editorRight - _searchBar.Width - 8, editorTop + 4);
            if (_replaceBar.Visible)
                _replaceBar.Location = new Point(editorRight - _replaceBar.Width - 8, editorTop + 4);
            _editorTopRightCache = new Point(editorRight, editorTop);
        }

        private static string ReplaceAllOccurrences(string source, string find, string repl)
        {
            if (string.IsNullOrEmpty(find)) return source;
            int idx = source.IndexOf(find, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return source;
            var sb = new System.Text.StringBuilder();
            int last = 0; int findLen = find.Length;
            while (idx >= 0)
            {
                sb.Append(source, last, idx - last);
                sb.Append(repl);
                last = idx + findLen;
                idx = source.IndexOf(find, last, StringComparison.OrdinalIgnoreCase);
            }
            sb.Append(source, last, source.Length - last);
            return sb.ToString();
        }
        private TreeNode? FindNodeRecursive(TreeNode node, string filePath)
        {
            if (node.Tag is string tagPath && string.Equals(tagPath, filePath, StringComparison.OrdinalIgnoreCase))
                return node;
            foreach (TreeNode child in node.Nodes)
            {
                var hit = FindNodeRecursive(child, filePath);
                if (hit != null) return hit;
            }
            return null;
        }

        // --- interne Implementierungen ---
        private void ReplaceProjectFindNextInternal(string pattern)
        {
            if (string.IsNullOrEmpty(_projectRoot)) { return; }
            if (!string.Equals(pattern, _replaceProjectPatternCache, StringComparison.Ordinal))
            {
                _replaceProjectPatternCache = pattern;
                _replaceProjectFileCache = null;
                _replaceProjectCurrentFileIndex = -1;
                _replaceProjectLastPos = -1;
            }
            if (_replaceProjectFileCache == null)
            {
                _replaceProjectFileCache = Directory.GetFiles(_projectRoot, "*.cs", SearchOption.AllDirectories);
                Array.Sort(_replaceProjectFileCache, StringComparer.OrdinalIgnoreCase);
                _replaceProjectCurrentFileIndex = _replaceProjectFileCache.ToList().FindIndex(f => string.Equals(f, _currentFile, StringComparison.OrdinalIgnoreCase));
                if (_replaceProjectCurrentFileIndex < 0) _replaceProjectCurrentFileIndex = 0;
                _replaceProjectLastPos = -1;
            }
            if (_replaceProjectFileCache.Length == 0) return;
            if (_replaceProjectCurrentFileIndex >= _replaceProjectFileCache.Length) _replaceProjectCurrentFileIndex = 0;
            var curFile = _replaceProjectFileCache[_replaceProjectCurrentFileIndex];
            if (!string.Equals(curFile, _currentFile, StringComparison.OrdinalIgnoreCase))
            {
                OpenFile(curFile);
                SelectProjectTreeNodeByPath(curFile);
                _replaceProjectLastPos = -1;
            }
            var text = Editor.Text;
            int from = _replaceProjectLastPos + 1;
            if (from < 0) from = 0;
            int idx = from < text.Length ? text.IndexOf(pattern, from, StringComparison.OrdinalIgnoreCase) : -1;
            if (idx >= 0)
            {
                _replaceProjectLastPos = idx;
                Editor.SetSelection(idx + pattern.Length, idx);
                Editor.ScrollCaret();
                return;
            }
            for (int advance = 1; advance <= _replaceProjectFileCache.Length; advance++)
            {
                int nextIndex = (_replaceProjectCurrentFileIndex + advance) % _replaceProjectFileCache.Length;
                var file = _replaceProjectFileCache[nextIndex];
                try
                {
                    var content = File.ReadAllText(file);
                    int hit = content.IndexOf(pattern, StringComparison.OrdinalIgnoreCase);
                    if (hit >= 0)
                    {
                        _replaceProjectCurrentFileIndex = nextIndex;
                        OpenFile(file);
                        SelectProjectTreeNodeByPath(file);
                        _replaceProjectLastPos = hit;
                        Editor.SetSelection(hit + pattern.Length, hit);
                        Editor.ScrollCaret();
                        return;
                    }
                }
                catch { }
            }
        }
    }

    public sealed partial class RoslynServices
    {

        private MSBuildWorkspace? _ws; private Project? _project; private readonly SemaphoreSlim _loadSemaphore = new(1, 1); private bool _isLoading; public bool IsProjectLoaded => _project != null;
        public async Task LoadProjectAsync(string csprojPath)
        {
            if (string.IsNullOrWhiteSpace(csprojPath) || !File.Exists(csprojPath)) return; await _loadSemaphore.WaitAsync(); try { if (_project != null || _isLoading) return; _isLoading = true; if (!MSBuildLocator.IsRegistered) { try { var instances = MSBuildLocator.QueryVisualStudioInstances().ToArray(); if (instances.Length > 0) MSBuildLocator.RegisterInstance(instances.OrderByDescending(i => i.Version).First()); else MSBuildLocator.RegisterDefaults(); } catch (Exception ex) { Debug.WriteLine("MSBuildLocator registration failed: " + ex.Message); } } var props = new Dictionary<string, string> { { "DesignTimeBuild", "true" }, { "BuildingInsideVisualStudio", "true" } }; _ws = MSBuildWorkspace.Create(props); _ws.WorkspaceFailed += (s, e) => Debug.WriteLine($"[WorkspaceFailed] {e.Diagnostic.Kind}: {e.Diagnostic.Message}"); try { _project = await _ws.OpenProjectAsync(csprojPath); } catch (Exception ex) { Debug.WriteLine("OpenProjectAsync failed: " + ex.Message); _project = null; } } finally { _isLoading = false; _loadSemaphore.Release(); }
        }
        private RoslynDocument? FindDocument(string filePath) => _ws?.CurrentSolution.Projects.SelectMany(p => p.Documents).FirstOrDefault(d => string.Equals(d.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        public RoslynDocument? GetDocument(string filePath) => FindDocument(filePath);
        public async Task UpdateOpenDocumentAsync(string filePath, string text)
        { if (_ws == null || string.IsNullOrWhiteSpace(filePath)) return; try { var doc = FindDocument(filePath); if (doc is null && _project != null) { var docIdNew = DocumentId.CreateNewId(_project.Id); var newSolution = _ws.CurrentSolution.AddDocument(docIdNew, Path.GetFileName(filePath), SourceText.From(text), filePath: filePath); _ws.TryApplyChanges(newSolution); } else if (doc is not null) { var newDoc = doc.WithText(SourceText.From(text)); _ws.TryApplyChanges(newDoc.Project.Solution); } } catch (Exception ex) { Debug.WriteLine("UpdateOpenDocumentAsync error: " + ex.Message); } }
        public async Task<(CompletionItem[] items, int start)> GetCompletionsAsync(string filePath, string text, int caret)
        {
            if (_ws == null || _project == null) return (Array.Empty<CompletionItem>(), caret); await UpdateOpenDocumentAsync(filePath, text); var doc = FindDocument(filePath); if (doc is null) return (Array.Empty<CompletionItem>(), caret); try { var service = CompletionService.GetService(doc); if (service == null) return (Array.Empty<CompletionItem>(), caret); var triggerChar = caret > 0 && caret <= text.Length ? text[caret - 1] : ' '; var results = await service.GetCompletionsAsync(doc, caret, trigger: CompletionTrigger.CreateInsertionTrigger(triggerChar)); if (results == null) return (Array.Empty<CompletionItem>(), caret); return (results.ItemsList.ToArray(), results.Span.Start); } catch (Exception ex) { Debug.WriteLine("GetCompletionsAsync error: " + ex.Message); return (Array.Empty<CompletionItem>(), caret); }
        }
        public async Task<(string FilePath, int Line, int Column)?> GoToDefinitionAsync(string filePath, string text, int caret)
        {
            if (_ws == null) return null; await UpdateOpenDocumentAsync(filePath, text); var doc = FindDocument(filePath); if (doc == null) return null; try { var semantic = await doc.GetSemanticModelAsync(); var tree = await doc.GetSyntaxTreeAsync(); if (semantic == null || tree == null) return null; var root = await tree.GetRootAsync(); var token = root.FindToken(Math.Max(0, caret - 1)); var symbol = semantic.GetSymbolInfo(token.Parent!).Symbol ?? semantic.GetDeclaredSymbol(token.Parent!); if (symbol == null) return null; var def = await SymbolFinder.FindSourceDefinitionAsync(symbol, _ws.CurrentSolution) ?? symbol; var loc = def.Locations.FirstOrDefault(l => l.IsInSource); if (loc == null) return null; var linePos = loc.GetLineSpan().StartLinePosition; return (loc.SourceTree!.FilePath!, linePos.Line, linePos.Character); } catch (Exception ex) { Debug.WriteLine("GoToDefinitionAsync error: " + ex.Message); return null; }
        }
        public async Task<Dictionary<string, string>?> RenameSymbolAsync(string filePath, string text, int caret, string newName)
        {
            if (_ws == null || string.IsNullOrWhiteSpace(newName)) return null;
            try
            {
                await UpdateOpenDocumentAsync(filePath, text);
                var doc = FindDocument(filePath);
                if (doc is null) return null;
                var semantic = await doc.GetSemanticModelAsync();
                var tree = await doc.GetSyntaxTreeAsync();
                if (semantic == null || tree == null) return null;
                var root = await tree.GetRootAsync();

                // Robust token retrieval (caret might be at end of identifier)
                int pos = Math.Min(Math.Max(caret - 1, 0), root.FullSpan.End - 1);
                var token = root.FindToken(pos);

                ISymbol? symbol = null;
                SyntaxNode? current = token.Parent;

                // Try lookup symbol info on ascending nodes
                while (current != null && symbol == null)
                {
                    symbol = semantic.GetSymbolInfo(current).Symbol ?? semantic.GetDeclaredSymbol(current);
                    current = current.Parent;
                }
                if (symbol == null) return null;
                if (string.Equals(symbol.Name, newName, StringComparison.Ordinal)) return new Dictionary<string, string>();

                var solution = _ws.CurrentSolution;
                Solution newSolution;
                try
                {
                    newSolution = await Renamer.RenameSymbolAsync(solution, symbol, newName, _ws.Options);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Renamer.RenameSymbolAsync failed: " + ex.Message);
                    return null;
                }
                if (ReferenceEquals(solution, newSolution)) return null;

                var changes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var proj in newSolution.Projects)
                {
                    foreach (var d in proj.Documents)
                    {
                        var oldDoc = solution.GetDocument(d.Id);
                        if (oldDoc == null) continue;
                        var newTextSource = await d.GetTextAsync();
                        var oldTextSource = await oldDoc.GetTextAsync();
                        if (!newTextSource.ContentEquals(oldTextSource))
                        {
                            if (!string.IsNullOrEmpty(d.FilePath))
                                changes[d.FilePath!] = newTextSource.ToString();
                        }
                    }
                }

                if (changes.Count == 0) return null;
                if (!_ws.TryApplyChanges(newSolution))
                {
                    Debug.WriteLine("TryApplyChanges failed after rename.");
                }
                return changes;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("RenameSymbolAsync error (outer): " + ex.Message);
                return null;
            }
        }
        public async Task<IReadOnlyList<string>> LookupInstanceMemberNamesAsync(string filePath, string text, int position)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (_ws == null || _project == null) return names.ToList();
            await UpdateOpenDocumentAsync(filePath, text);
            var doc = FindDocument(filePath);
            if (doc == null) return names.ToList();
            var semantic = await doc.GetSemanticModelAsync();
            var root = await doc.GetSyntaxRootAsync();
            if (semantic == null || root == null) return names.ToList();
            var token = root.FindToken(Math.Min(position, root.FullSpan.End - 1));
            var node = token.Parent;
            INamedTypeSymbol? typeSym = null;
            while (node != null && typeSym == null)
            {
                if (node is TypeDeclarationSyntax tds) typeSym = semantic.GetDeclaredSymbol(tds) as INamedTypeSymbol;
                node = node.Parent;
            }
            if (typeSym == null) return names.ToList();
            foreach (var sym in semantic.LookupSymbols(position).Where(s => !s.IsStatic && s.ContainingType != null)) {
                var ct = sym.ContainingType;
                bool inHierarchy = ct != null && (SymbolEqualityComparer.Default.Equals(ct, typeSym) || IsBaseOf(typeSym, ct));
                if (!inHierarchy) continue;
                switch (sym)
                {
                    case IMethodSymbol ms when ms.MethodKind == MethodKind.Ordinary: names.Add(ms.Name); break;
                    case IPropertySymbol ps: names.Add(ps.Name); break;
                    case IFieldSymbol fs when !fs.IsImplicitlyDeclared && !fs.Name.StartsWith("<"): names.Add(fs.Name); break;
                    case IEventSymbol es: names.Add(es.Name); break;
                }
            }
            return names.ToList();
            static bool IsBaseOf(INamedTypeSymbol derived, INamedTypeSymbol candidate)
            {
                var b = derived.BaseType;
                while (b != null)
                {
                    if (SymbolEqualityComparer.Default.Equals(b, candidate)) return true;
                    b = b.BaseType;
                }
                return false;
            }
        }
        public async Task<IReadOnlyList<string>> EnumerateHierarchyInstanceMembersAsync(string filePath, string text, int position)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (_ws == null || _project == null) return names.ToList();
            await UpdateOpenDocumentAsync(filePath, text);
            var doc = FindDocument(filePath);
            if (doc == null) return names.ToList();
            var semantic = await doc.GetSemanticModelAsync();
            var root = await doc.GetSyntaxRootAsync();
            if (semantic == null || root == null) return names.ToList();
            var token = root.FindToken(Math.Min(position, root.FullSpan.End - 1));
            var node = token.Parent;
            INamedTypeSymbol? typeSym = null;
            while (node != null && typeSym == null)
            {
                if (node is TypeDeclarationSyntax tds)
                    typeSym = semantic.GetDeclaredSymbol(tds) as INamedTypeSymbol;
                node = node?.Parent;
            }
            if (typeSym == null) return names.ToList();
            void Add(INamedTypeSymbol t)
            {
                foreach (var member in t.GetMembers())
                {
                    if (member.IsImplicitlyDeclared) continue;
                    if (member.IsStatic) continue;
                    if (member.DeclaredAccessibility == AccessibilityCode.Private && !SymbolEqualityComparer.Default.Equals(t, typeSym)) continue;
                    switch (member)
                    {
                        case IPropertySymbol p: names.Add(p.Name); break;
                        case IFieldSymbol f when !f.Name.StartsWith("<"): names.Add(f.Name); break;
                        case IMethodSymbol m when m.MethodKind == MethodKind.Ordinary: names.Add(m.Name); break;
                        case IEventSymbol e: names.Add(e.Name); break;
                    }
                }
            }
            for (var t = typeSym; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
                Add(t);
            return names.ToList();
        }
        public async Task<IReadOnlyList<string>> FindTypeCandidatesAsync(string filePath, string text, string prefix)
        {
            var list = new HashSet<string>(StringComparer.Ordinal);
            if (_ws == null || _project == null || string.IsNullOrWhiteSpace(prefix)) return list.ToList();
            await UpdateOpenDocumentAsync(filePath, text);
            var doc = FindDocument(filePath);
            if (doc == null) return list.ToList();
            var root = await doc.GetSyntaxRootAsync();
            var semantic = await doc.GetSemanticModelAsync();
            if (root == null || semantic == null) return list.ToList();

            string currentNs = "";
            var nsDecl = root.DescendantNodes().OfType<FileScopedNamespaceDeclarationSyntax>().FirstOrDefault();
            if (nsDecl != null)
                currentNs = nsDecl.Name.ToString();
            else
            {
                var blockNs = root.DescendantNodes().OfType<NamespaceDeclarationSyntax>().FirstOrDefault();
                if (blockNs != null) currentNs = blockNs.Name.ToString();
            }

            var fileUsings = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
                                  .Select(u => u.Name.ToString())
                                  .ToHashSet(StringComparer.Ordinal);

            var compilation = semantic.Compilation;
            void VisitNamespace(INamespaceSymbol ns)
            {
                foreach (var member in ns.GetMembers())
                {
                    if (member is INamespaceSymbol childNs)
                    {
                        VisitNamespace(childNs);
                    }
                    else if (member is INamedTypeSymbol typeSym)
                    {
                        if (typeSym.Name.Length == 0) continue;
                        if (!typeSym.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        if (typeSym.TypeKind == TypeKind.Error) continue;
                        if (typeSym.DeclaredAccessibility is not (AccessibilityCode.Public or AccessibilityCode.Internal)) continue;
                        if (typeSym.DeclaredAccessibility == AccessibilityCode.Internal && !SymbolEqualityComparer.Default.Equals(typeSym.ContainingAssembly, compilation.Assembly))
                            continue;
                        var typeNs = typeSym.ContainingNamespace?.ToDisplayString() ?? string.Empty;
                        string shortName = typeSym.Name;
                        string fullyQualified = typeSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", string.Empty);
                        if (string.Equals(typeNs, currentNs, StringComparison.Ordinal) || string.IsNullOrEmpty(typeNs))
                        {
                            list.Add(shortName);
                        }
                        else
                        {
                            bool imported = fileUsings.Contains(typeNs);
                            if (imported) list.Add(shortName); // allow short name because namespace imported
                            string minimal = typeNs + "." + shortName;
                            list.Add(minimal);
                            list.Add(fullyQualified);
                        }
                    }
                }
            }
            VisitNamespace(compilation.GlobalNamespace);
            return list.ToList();
        }

        public async Task<string?> AddUsingIfUniqueTypeAsync(string filePath, string text, string typeName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(typeName) || _ws == null || _project == null) return null;
                await UpdateOpenDocumentAsync(filePath, text);
                var doc = FindDocument(filePath);
                if (doc == null) return null;
                var semantic = await doc.GetSemanticModelAsync();
                var root = await doc.GetSyntaxRootAsync() as CSharpSyntaxNode;
                if (semantic == null || root == null) return null;
                // Already resolvable?
                var existing = semantic.LookupNamespacesAndTypes(root.FullSpan.Start, name: typeName);
                if (existing.Any(sym => sym is INamedTypeSymbol)) return null; // already available
                // Collect candidate types (public/internal) by traversing namespaces
                var compilation = semantic.Compilation;
                var candidates = new List<INamedTypeSymbol>();
                void VisitNamespace(INamespaceSymbol ns)
                {
                    foreach (var m in ns.GetMembers())
                    {
                        if (m is INamespaceSymbol child) VisitNamespace(child);
                        else if (m is INamedTypeSymbol t && t.Name.Equals(typeName, StringComparison.Ordinal))
                        {
                            if (t.DeclaredAccessibility is AccessibilityCode.Public or AccessibilityCode.Internal)
                            {
                                if (t.DeclaredAccessibility == AccessibilityCode.Internal && !SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, compilation.Assembly)) continue;
                                candidates.Add(t);
                            }
                        }
                    }
                }
                VisitNamespace(compilation.GlobalNamespace);
                if (candidates.Count != 1) return null; // only auto if unique
                var target = candidates[0];
                var nsName = target.ContainingNamespace?.ToDisplayString() ?? string.Empty;
                if (string.IsNullOrEmpty(nsName)) return null;
                // Already has using?
                if (root.DescendantNodes().OfType<UsingDirectiveSyntax>().Any(u => u.Name.ToString() == nsName)) return null;
                // Insert using (keep at top, after existing usings, before namespace/type decl)
                var usingDirective = SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(nsName)).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);
                var firstNonUsing = root.ChildNodes().FirstOrDefault(n => n is not UsingDirectiveSyntax && n.Kind() != SyntaxKind.ShebangDirectiveTrivia);
                var usings = root.DescendantNodes().OfType<UsingDirectiveSyntax>().ToList();
                SyntaxNode newRoot;
                if (usings.Count > 0)
                {
                    var lastUsing = usings.Last();
                    newRoot = root.InsertNodesAfter(lastUsing, new[] { usingDirective });
                }
                else if (firstNonUsing != null)
                {
                    newRoot = root.InsertNodesBefore(firstNonUsing, new[] { usingDirective });
                }
                else
                {
                    // root has no usings; prepend at top
                    newRoot = root.WithLeadingTrivia(usingDirective.GetLeadingTrivia())
                                   .InsertNodesBefore(root.ChildNodes().FirstOrDefault()!, new[] { usingDirective });
                }
                var newText = newRoot.NormalizeWhitespace().ToFullString();
                return newText;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("AddUsingIfUniqueTypeAsync error: " + ex.Message);
                return null;
            }
        }
    }
}
