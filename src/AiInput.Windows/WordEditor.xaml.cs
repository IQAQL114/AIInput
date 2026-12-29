using System.Windows;
using AiInput.Windows.Configuration;
using AiInput.Windows.Hotword;

namespace AiInput.Windows;

internal enum WordMode { Terms, Replace, Rules }
internal sealed record WordRow(string Title, string Detail, string Value, string State, object Source);

public partial class WordEditor : Window
{
    private readonly WordMode _mode;
    private readonly WordRow? _row;
    private readonly HotwordStore _store;
    private readonly InjectionOptions _settings;

    internal WordEditor(WordMode mode, WordRow? row, HotwordStore store, InjectionOptions settings)
    {
        InitializeComponent();
        _mode = mode;
        _row = row;
        _store = store;
        _settings = settings;
        var term = mode == WordMode.Terms;
        var rules = mode == WordMode.Rules;
        var name = mode switch { WordMode.Terms => "热词", WordMode.Replace => "固定纠错", _ => "上下文规则" };
        Heading.Text = Title = (row is null ? "添加" : "编辑") + name;
        Height = Math.Min(rules ? 550 : term ? 508 : 415, SystemParameters.WorkArea.Height - 12);
        WeightGroup.Visibility = NoteGroup.Visibility = term ? Visibility.Visible : Visibility.Collapsed;
        RuleGroup.Visibility = rules ? Visibility.Visible : Visibility.Collapsed;
        Help.Text = term ? "保存后下次录音生效。支持热词的模型会收到词条和权重。"
            : "应用后请点击主窗口的「保存设置」。";
        Accept.Content = term ? "保存热词" : "应用到设置";
        switch (mode)
        {
            case WordMode.Terms:
                HintText.Text = "别名不强制替换文字。需要自动改字时，请另加固定纠错。";
                TermBox.MaxLength = 24;
                if (row?.Source is HotwordEntry word)
                {
                    TermBox.Text = word.Term;
                    SecondBox.Text = string.Join("，", word.Aliases);
                    NoteBox.Text = word.Note;
                    WeightBox.Text = word.Weight.ToString();
                    if (!word.IsActive) HintText.Text = "保存后转为手动热词，不再等待观察期。";
                }
                break;
            case WordMode.Replace:
                TermLabel.Text = "识别成";
                SecondLabel.Text = "改为";
                TermBox.Text = row?.Title ?? "";
                SecondBox.Text = row?.Detail ?? "";
                HintText.Text = "使用完整词组以减少误改。两栏相同时会保护这个词组。";
                break;
            case WordMode.Rules:
                TermLabel.Text = "匹配表达式 · .NET 正则";
                SecondLabel.Text = "替换内容";
                HintText.Text = "在本机按顺序执行。可用 $1 引用分组。每条规则有运行时限。";
                if (row?.Source is ContextRule rule)
                {
                    TermBox.Text = rule.Pattern;
                    SecondBox.Text = rule.Replacement;
                    DescriptionBox.Text = rule.Description;
                    EnabledBox.IsChecked = rule.Enabled;
                }
                break;
        }
        Loaded += (_, _) => TermBox.Focus();
    }

    private void Accept_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var key = TermBox.Text.Trim();
            var value = SecondBox.Text.Trim();
            if (key.Length == 0 || (_mode != WordMode.Terms && value.Length == 0))
                throw new InvalidDataException("请填写完整的词条内容。");
            switch (_mode)
            {
                case WordMode.Terms:
                    if (!int.TryParse(WeightBox.Text.Trim(), out var weight))
                        throw new InvalidDataException("请填写整数权重。");
                    _store.UpsertManual(_row?.Title, key, weight, NoteBox.Text, value.Split([',','，',';','；','、']));
                    break;
                case WordMode.Replace:
                    var table = _settings.WordReplacements;
                    if (table.Keys.Any(n => n != _row?.Title && n.Equals(key, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("此纠错词已存在。");
                    if (_row is not null && _row.Title != key) table.Remove(_row.Title);
                    table[key] = value;
                    break;
                case WordMode.Rules:
                    var rules = _settings.ContextRules;
                    if (rules.Any(r => r != _row?.Source && r.Pattern == key))
                        throw new InvalidDataException("此规则已存在。");
                    var rule = new ContextRule
                    {
                        Description = DescriptionBox.Text.Trim(), Pattern = key,
                        Replacement = value, Enabled = EnabledBox.IsChecked == true
                    };
                    rule.Validate();
                    if (_row?.Source is ContextRule old) rules[rules.IndexOf(old)] = rule;
                    else rules.Add(rule);
                    break;
            }
            DialogResult = true;
        }
        catch (Exception ex) { Problem.Text = SettingsFile.ErrorText(ex); }
    }
}
