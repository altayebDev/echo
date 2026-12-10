using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Echo.Core.Audio.Pipeline;

namespace Echo.Core.ViewModels;

public partial class HomeViewModel : ViewModelBase
{
    private readonly IAudioEngine _engine;
    private readonly GainStage? _gainStage;
    private readonly SynchronizationContext? _uiContext;

    public HomeViewModel(IAudioEngine engine, GainStage? gainStage = null)
    {
        _engine = engine;
        _gainStage = gainStage;
        _uiContext = SynchronizationContext.Current;   // captured on the UI thread
        _engine.StateChanged += OnEngineStateChanged;
        Refresh();
        ListeningControls.ToggleListening = () => ToggleEngineCommand.Execute(null);
    }

    public override string Title => "Home";

    [ObservableProperty]
    private string _engineStatus = "Stopped";

    [ObservableProperty]
    private string _pipelineDescription =
        "Microphone → lock-free ring → master volume → headphones · no EQ yet (Phase 4)";

    [ObservableProperty]
    private string? _lastError;

    [ObservableProperty]
    private int _volumePercent = 100;   // 100 % = unity gain (1.0)

    // Slider → GainStage. 0 = mute, 100 = unity (no change),
    // 200 = +6 dB, 400 = +12 dB (ceiling).
    partial void OnVolumePercentChanged(int value)
    {
        _gainStage?.Gain = Math.Clamp(value, 0, 1000) / 100f;
    }

    public bool IsRunning => _engine.State
        is EngineState.Running or EngineState.Starting or EngineState.Stopping;

    [RelayCommand]
    private void ToggleEngine()
    {
        try
        {
            if (_engine.State == EngineState.Stopped) _engine.Start();
            else _engine.Stop();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        Refresh();
    }

    private void OnEngineStateChanged(object? sender, EventArgs e)
    {
        if (SynchronizationContext.Current == _uiContext) Refresh();
        else _uiContext?.Post(_ => Refresh(), null);
    }

    private void Refresh()
    {
        EngineStatus = _engine.State.ToString();
        LastError = _engine.LastError?.Message;
        OnPropertyChanged(nameof(IsRunning));
    }
}
