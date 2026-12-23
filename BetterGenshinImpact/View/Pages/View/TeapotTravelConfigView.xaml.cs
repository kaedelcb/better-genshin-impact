using System.Globalization;
using System.Windows.Controls;
using BetterGenshinImpact.Service.I18n;

namespace BetterGenshinImpact.View.Pages.View;

public partial class TeapotTravelConfigView : UserControl
{
    public TeapotTravelConfigView()
    {
        InitializeComponent();
    }

    private void PrimaryRoleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PrimaryRole.SelectedItem is "自动") MoreSettings.IsChecked = true;
    }
}

public sealed class TravelDistanceValidationRule : ValidationRule
{
    public override ValidationResult Validate(object value, CultureInfo cultureInfo) =>
        int.TryParse(value as string, NumberStyles.Integer, cultureInfo, out var distance) && distance >= 0
            ? ValidationResult.ValidResult
            : new ValidationResult(false, I18nService.Instance.Translate("请输入非负整数"));
}

public sealed class TravelArrivalDistanceValidationRule : ValidationRule
{
    public override ValidationResult Validate(object value, CultureInfo cultureInfo) =>
        int.TryParse(value as string, NumberStyles.Integer, cultureInfo, out var distance) && distance > 0
            ? ValidationResult.ValidResult
            : new ValidationResult(false, I18nService.Instance.Translate("请输入正整数"));
}

public sealed class AnastasyaSprintIntervalValidationRule : ValidationRule
{
    public override ValidationResult Validate(object value, CultureInfo cultureInfo) =>
        double.TryParse(value as string, NumberStyles.Float, cultureInfo, out var seconds) &&
        double.IsFinite(seconds) && (seconds == 0 || seconds >= 0.2)
            ? ValidationResult.ValidResult
            : new ValidationResult(false, I18nService.Instance.Translate("冲刺间隔应为0或不小于0.2秒"));
}
