using System.Windows;
using System.Windows.Controls;
using Kagemusha.Models;
using Kagemusha.Services;

namespace Kagemusha;

public partial class PresetsWindow : Window
{
    public List<RoutingRule> RulesToAdd { get; } = new();

    public PresetsWindow()
    {
        InitializeComponent();
        WindowThemeHelper.AnimateModalOpen(this);
    }

    private void AddYouTube_Click(object sender, RoutedEventArgs e) =>
        AddPack(sender, RulePresetsService.GetYouTubePreset());

    private void AddDiscord_Click(object sender, RoutedEventArgs e) =>
        AddPack(sender, RulePresetsService.GetDiscordPreset());

    private void AddTelegram_Click(object sender, RoutedEventArgs e) =>
        AddPack(sender, RulePresetsService.GetTelegramPreset());

    private void AddAi_Click(object sender, RoutedEventArgs e) =>
        AddPack(sender, RulePresetsService.GetAiPreset());

    private void AddGames_Click(object sender, RoutedEventArgs e) =>
        AddPack(sender, RulePresetsService.GetGamesDirectPreset());

    private void AddPack(object sender, List<RoutingRule> rules)
    {
        RulesToAdd.AddRange(rules);
        if (sender is Button btn)
        {
            btn.Content = "Добавлено";
            btn.IsEnabled = false;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = RulesToAdd.Count > 0;
        Close();
    }
}
