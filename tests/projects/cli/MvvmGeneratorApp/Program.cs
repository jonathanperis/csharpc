using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

var vm = new CounterViewModel();
var log = new List<string>();
vm.PropertyChanged += (_, e) => log.Add($"changed:{e.PropertyName}");
vm.IncrementCommand.Execute(null);
vm.Label = "beta";
Console.WriteLine($"count={vm.Count} label={vm.Label} summary={vm.Summary} log={string.Join(",", log)}");

public partial class CounterViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private int _count = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private string _label = "alpha";

    public string Summary => $"{Label}:{Count}";

    [RelayCommand]
    private void Increment() => Count++;
}
