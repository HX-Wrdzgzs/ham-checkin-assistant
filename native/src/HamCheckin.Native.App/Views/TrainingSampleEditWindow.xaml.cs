using System.Windows;
using HamCheckin.Native.App.Infrastructure;
using HamCheckin.Native.App.ViewModels;
using HamCheckin.Native.Core.Training;

namespace HamCheckin.Native.App.Views;

/// <summary>训练样本的七字段编辑框：只回传变化后的 final，修正记录由 ViewModel 生成。</summary>
public partial class TrainingSampleEditWindow : Window
{
    private readonly TrainingSampleRow _row;

    public TrainingSampleEditWindow(TrainingSampleRow row)
    {
        _row = row ?? throw new ArgumentNullException(nameof(row));
        InitializeComponent();
        WindowPlacement.Attach(this);
        SourceInitialized += (_, _) => WindowsBackdrop.Apply(this);
        CallsignBox.Text = Value(TrainingFieldNames.Callsign);
        QthBox.Text = Value(TrainingFieldNames.Qth);
        DeviceBox.Text = Value(TrainingFieldNames.Device);
        AntennaBox.Text = Value(TrainingFieldNames.Antenna);
        PowerBox.Text = Value(TrainingFieldNames.Power);
        SignalBox.Text = Value(TrainingFieldNames.Signal);
        NoteBox.Text = Value(TrainingFieldNames.Note);
        Loaded += (_, _) => CallsignBox.Focus();
    }

    public IReadOnlyDictionary<string, string> Result { get; private set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private string Value(string field) =>
        _row.Sample.Final.TryGetValue(field, out var value) ? value ?? string.Empty : string.Empty;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TrainingFieldNames.Callsign] = CallsignBox.Text.Trim(),
            [TrainingFieldNames.Qth] = QthBox.Text.Trim(),
            [TrainingFieldNames.Device] = DeviceBox.Text.Trim(),
            [TrainingFieldNames.Antenna] = AntennaBox.Text.Trim(),
            [TrainingFieldNames.Power] = PowerBox.Text.Trim(),
            [TrainingFieldNames.Signal] = SignalBox.Text.Trim(),
            [TrainingFieldNames.Note] = NoteBox.Text.Trim()
        };
        DialogResult = true;
    }
}
