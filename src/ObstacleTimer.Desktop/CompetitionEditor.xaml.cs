using System.Globalization;
using System.Windows.Controls;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public partial class CompetitionEditor : UserControl
{
    public CompetitionEditor() => InitializeComponent();

    int legacySeeds;
    internal void Populate(CompetitionInformation information)
    {
        NameField.Text = information.Name;
        CourseField.Text = information.CourseName;
        LengthField.Text = information.LengthMetres?.ToString(CultureInfo.InvariantCulture) ?? "";
        UpperField.Text = information.StartAltitude?.ToString(CultureInfo.InvariantCulture) ?? "";
        LowerField.Text = information.FinishAltitude?.ToString(CultureInfo.InvariantCulture) ?? "";
        GatesField.Text = information.GateCount?.ToString() ?? "";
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
        legacySeeds=information.FirstSeedCount;
        ReverseField.IsChecked=legacySeeds>0?null:information.ReverseSecondRun;
        ReverseField.Content=legacySeeds>0?"第二轮逆序出发（未更改时保留原种子组）":"第二轮逆序出发";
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
            ReadDecimal(AirField, "气温"), ReadDecimal(SnowTemperatureField, "雪温"), SnowConditionField.Text.Trim(),
            SkiCrossField.IsChecked == true, SnowboardCrossField.IsChecked == true, MixedTeamField.IsChecked == true, QuotaField.SelectedIndex == 1 ? 32 : 16,
            SmallFinalField.IsChecked == true, SnowboardCrossField.IsChecked==true && ReverseField.IsChecked==null?legacySeeds:0)
        {
            ReverseSecondRun=SnowboardCrossField.IsChecked==true && ReverseField.IsChecked==true,
            CourseName = CourseField.Text.Trim(),
            LengthMetres = ReadDecimal(LengthField,"赛道长度"),
            StartAltitude = ReadDecimal(UpperField,"起点海拔"),
            FinishAltitude = ReadDecimal(LowerField,"终点海拔"),
            GateCount = string.IsNullOrWhiteSpace(GatesField.Text) ? null :
                int.TryParse(GatesField.Text,out var gates) ? gates : throw new DomainException("旗门数需填写整数")
        };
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

    private static decimal? ReadDecimal(TextBox field, string label)
    {
        string text = field.Text.Trim();
        if (text.Length == 0) return null;
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var temperature)
            ? temperature : throw new DomainException($"请用数字填写{label}，例如 -6.5");
    }

    private void InvalidDate(object? sender, DatePickerDateValidationErrorEventArgs args) => args.ThrowException = false;
}
