using System.Windows;
using System.Windows.Input;
using Kagemusha.Models;
using Kagemusha.Services;

namespace Kagemusha;

public partial class RuleEditorWindow : Window
{
    public RoutingRule? ResultRule { get; private set; }

    public RuleEditorWindow(RoutingRule? existingRule = null)
    {
        InitializeComponent();

        if (existingRule != null)
        {
            TitleText.Text = "Изменить правило";
            ValueBox.Text = existingRule.Value;
            DisplayNameBox.Text = existingRule.DisplayName;

            TypeProcessRadio.IsChecked = existingRule.Type == RuleType.ProcessName;
            TypeGeositeRadio.IsChecked = existingRule.Type == RuleType.Geosite;
            TypeDomainRadio.IsChecked = existingRule.Type == RuleType.DomainSuffix;
            TypeKeywordRadio.IsChecked = existingRule.Type == RuleType.DomainKeyword;
            TypeIpRadio.IsChecked = existingRule.Type == RuleType.IpCidr;

            ActionProxyRadio.IsChecked = existingRule.Action == RuleAction.Proxy;
            ActionDirectRadio.IsChecked = existingRule.Action == RuleAction.Direct;
            ActionBlockRadio.IsChecked = existingRule.Action == RuleAction.Block;
        }

        Loaded += (_, _) =>
        {
            UpdateTypeHints();
            ValueBox.Focus();
        };
        WindowThemeHelper.AnimateModalOpen(this);
    }

    private void TypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            UpdateTypeHints();
        }
    }

    private void UpdateTypeHints()
    {
        RuleType type = GetSelectedType();
        PickProcessBtn.Visibility = type == RuleType.ProcessName ? Visibility.Visible : Visibility.Collapsed;

        (string help, string placeholder) = type switch
        {
            RuleType.ProcessName => (
                "Трафик конкретной программы. Введите имя .exe или выберите из запущенных.",
                "Например: Telegram.exe"),
            RuleType.Geosite => (
                "Готовая база доменов сервиса (youtube, discord, telegram, google, openai).",
                "Например: youtube"),
            RuleType.DomainSuffix => (
                "Совпадение по домену и всем его поддоменам (claude.ai затронет api.claude.ai).",
                "Например: claude.ai"),
            RuleType.DomainKeyword => (
                "Любой домен, содержащий это слово или фрагмент.",
                "Например: hostland"),
            RuleType.IpCidr => (
                "Конкретный IP-адрес или подсеть в формате CIDR.",
                "Например: 1.1.1.1/32"),
            _ => ("Введите значение правила.", "Значение...")
        };

        TypeHelpText.Text = help;
        ValueBox.Tag = placeholder;
    }

    private RuleType GetSelectedType()
    {
        if (TypeGeositeRadio.IsChecked == true) return RuleType.Geosite;
        if (TypeDomainRadio.IsChecked == true) return RuleType.DomainSuffix;
        if (TypeKeywordRadio.IsChecked == true) return RuleType.DomainKeyword;
        if (TypeIpRadio.IsChecked == true) return RuleType.IpCidr;
        return RuleType.ProcessName;
    }

    private RuleAction GetSelectedAction()
    {
        if (ActionDirectRadio.IsChecked == true) return RuleAction.Direct;
        if (ActionBlockRadio.IsChecked == true) return RuleAction.Block;
        return RuleAction.Proxy;
    }

    private void PickProcess_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() == true && !string.IsNullOrWhiteSpace(picker.SelectedProcessExe))
        {
            ValueBox.Text = picker.SelectedProcessExe;
            ValueBox.Focus();
        }
    }

    private void ValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveAndClose();
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveAndClose();

    private void SaveAndClose()
    {
        string value = ValueBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            MessageBox.Show("Введите значение правила.", "Kagemusha", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultRule = new RoutingRule
        {
            Enabled = true,
            Type = GetSelectedType(),
            Value = value,
            DisplayName = DisplayNameBox.Text.Trim(),
            Action = GetSelectedAction()
        };

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
