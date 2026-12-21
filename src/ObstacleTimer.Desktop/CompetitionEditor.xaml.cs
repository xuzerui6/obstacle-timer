using System.Globalization;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class CompetitionEditor : UserControl
{
    public CompetitionEditor() => InitializeComponent();

    internal void Populate(CompetitionInformation information)
    {
        NameField.Text = information.Name;
        VenueField.Text = information.Venue;
        CodexField.Text = information.Codex;
        DateField.SelectedDate = information.Date?.ToDateTime(TimeOnly.MinValue);
        StartTimeField.Text = information.StartTime?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";
        EndDateField.SelectedDate = information.EndDate?.ToDateTime(TimeOnly.MinValue);
        TechnicalDelegateField.Text = information.TechnicalDelegate;
        ChiefField.Text = information.ChiefOfCompetition;
        RefereeField.Text = information.Referee;
        WeatherField.Text = information.Weather;
        AirField.Text = information.AirTemperature?.ToString(CultureInfo.InvariantCulture) ?? "";
        SnowTemperatureField.Text = information.SnowTemperature?.ToString(CultureInfo.InvariantCulture) ?? "";
        SnowConditionField.Text = information.SnowCondition;
        SkiCrossField.IsChecked = information.SkiCross;
        SnowboardCrossField.IsChecked = information.SnowboardCross;
        MixedTeamField.IsChecked = information.SnowboardMixedTeam;
        SmallFinalField.IsChecked = information.SmallFinal;
        SeedCount.Text=information.FirstSeedCount.ToString();
        SeedPanel.Visibility=information.SnowboardCross?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
        QuotaField.SelectedIndex = information.Quota == 32 ? 1 : 0;
    }

    private void SportChanged(object sender,System.Windows.RoutedEventArgs e)
    {
        if (SeedPanel!=null) SeedPanel.Visibility=sender==SnowboardCrossField?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
        if (MixedTeamField != null) MixedTeamField.IsChecked = sender == SnowboardCrossField;
    }

    internal void FocusName() => NameField.Focus();

    internal CompetitionInformation Read()
    {
        var information = new CompetitionInformation(NameField.Text.Trim(), VenueField.Text.Trim(), CodexField.Text.Trim(),
            ReadDate(DateField, "比赛日期"), ReadTime(StartTimeField.Text.Trim()), ReadDate(EndDateField, "结束日期"),
            TechnicalDelegateField.Text.Trim(), ChiefField.Text.Trim(), RefereeField.Text.Trim(), WeatherField.Text.Trim(),
            Temperature(AirField, "气温"), Temperature(SnowTemperatureField, "雪温"), SnowConditionField.Text.Trim(),
            SkiCrossField.IsChecked == true, SnowboardCrossField.IsChecked == true, MixedTeamField.IsChecked == true, QuotaField.SelectedIndex == 1 ? 32 : 16,
            SmallFinalField.IsChecked == true, SnowboardCrossField.IsChecked!=true?0:
                int.TryParse(SeedCount.Text,out var count)?count:throw new DomainException("请填写第一种子组人数，默认填 0"));
        information.Validate();
        return information;
    }

    private static DateOnly? ReadDate(DatePicker picker, string label)
    {
        string text = picker.Text.Trim();
        if (text.Length == 0) return null;
        return DateOnly.TryParse(text, picker.Language.GetSpecificCulture(), DateTimeStyles.None, out var date)
            ? date : throw new DomainException($"请检查{label}格式");
    }

    private static TimeOnly? ReadTime(string text)
    {
        if (text.Length == 0) return null;
        return TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time : throw new DomainException("开赛时间请使用 24 小时格式，例如 09:30");
    }

    private static decimal? Temperature(TextBox field, string label)
    {
        string text = field.Text.Trim();
        if (text.Length == 0) return null;
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var temperature)
            ? temperature : throw new DomainException($"请用数字填写{label}，例如 -6.5");
    }

    private void InvalidDate(object? sender, DatePickerDateValidationErrorEventArgs args) => args.ThrowException = false;
}
