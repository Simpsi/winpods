using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using WinPods.App.Resources;
using WinPods.App.Services;

namespace WinPods.App.Controls;

/// <summary>
/// Records a global shortcut (the macOS shortcut-recorder pattern). Click it, or press Space/Enter, then press the
/// combination: Ctrl, Alt or Windows plus one key. Esc cancels, Backspace clears it (<see cref="Gesture"/> = null:
/// the shortcut is off), and Tab, Shift+Tab or a click elsewhere leave without a change, so keyboard focus is never
/// trapped.
/// While it records, <see cref="IsRecording"/> is true (bind it <c>OneWayToSource</c>, so the owner can release the
/// global hotkey and the keys reach this control) and the label shows the modifiers held so far.
/// <para>
/// UI Automation: a button (Invoke starts recording) named "Name: label" ("Noise control shortcut: Ctrl + Alt + N")
/// with a read-only Value, both raised as changes while recording. Template in <c>Theme/Controls.xaml</c>.
/// </para>
/// </summary>
public class ShortcutRecorder : Control
{
    private static readonly string EmptyText = L.Get("Recorder_Empty");
    private static readonly string PromptText = L.Get("Recorder_Prompt");
    private static readonly string NeedsModifierText = L.Get("Recorder_NeedsModifier");

    public static readonly DependencyProperty GestureProperty = DependencyProperty.Register(
        nameof(Gesture), typeof(HotkeyGesture?), typeof(ShortcutRecorder),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnGestureChanged));

    public static readonly DependencyProperty IsRecordingProperty = DependencyProperty.Register(
        nameof(IsRecording), typeof(bool), typeof(ShortcutRecorder), new FrameworkPropertyMetadata(false));

    private static readonly DependencyPropertyKey DisplayTextPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(DisplayText), typeof(string), typeof(ShortcutRecorder), new FrameworkPropertyMetadata(EmptyText, OnDisplayTextChanged));

    public static readonly DependencyProperty DisplayTextProperty = DisplayTextPropertyKey.DependencyProperty;

    private bool _showingHint;

    static ShortcutRecorder()
    {
        FocusableProperty.OverrideMetadata(typeof(ShortcutRecorder), new FrameworkPropertyMetadata(true));
    }

    /// <summary>The recorded shortcut; null = none (off).</summary>
    public HotkeyGesture? Gesture
    {
        get => (HotkeyGesture?)GetValue(GestureProperty);
        set => SetValue(GestureProperty, value);
    }

    /// <summary>Set by the control only; true from the click until a shortcut, Esc, Backspace, Tab or lost focus.</summary>
    public bool IsRecording
    {
        get => (bool)GetValue(IsRecordingProperty);
        set => SetValue(IsRecordingProperty, value);
    }

    /// <summary>"Ctrl + Alt + N", "Record Shortcut" when empty, or the prompt while recording.</summary>
    public string DisplayText => (string)GetValue(DisplayTextProperty);

    /// <summary>Starts recording (also UIA Invoke). Ignored while disabled.</summary>
    public void StartRecording()
    {
        if (!IsEnabled || IsRecording)
            return;
        SetCurrentValue(IsRecordingProperty, true);
        ShowHeld(CurrentModifiers());
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ShortcutRecorderAutomationPeer(this);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        e.Handled = true;
        if (IsRecording)
        {
            StopRecording(); // a second click cancels, like Esc
            return;
        }

        Focus();
        StartRecording();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled)
            return;

        var modifiers = CurrentModifiers();
        if (!IsRecording)
        {
            if (modifiers == ModifierKeys.None && e.Key is Key.Space or Key.Enter)
            {
                StartRecording();
                e.Handled = true;
            }
            return;
        }

        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key,
        };

        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            StopRecording(); // and let Tab / Shift+Tab move focus on: never trap keyboard users
            return;
        }

        // Every other key belongs to the recorder now: Esc must not close the window, Alt must not open a menu.
        e.Handled = true;
        if (modifiers == ModifierKeys.None && key == Key.Escape)
        {
            StopRecording();
            return;
        }

        if (modifiers == ModifierKeys.None && key == Key.Back)
        {
            StopRecording();
            SetCurrentValue(GestureProperty, null);
            return;
        }

        if (key == Key.None || HotkeyGesture.IsModifierKey(key))
        {
            ShowHeld(modifiers);
            return;
        }

        var gesture = new HotkeyGesture(modifiers, key);
        if (!gesture.IsValid)
        {
            _showingHint = true;
            SetValue(DisplayTextPropertyKey, NeedsModifierText);
            return;
        }

        StopRecording();
        SetCurrentValue(GestureProperty, (HotkeyGesture?)gesture);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (!IsRecording)
            return;

        e.Handled = true;
        var modifiers = CurrentModifiers();
        if (!_showingHint || modifiers != ModifierKeys.None)
            ShowHeld(modifiers); // the hint stays until the next key, so it can be read
    }

    protected override void OnIsKeyboardFocusWithinChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusWithinChanged(e);
        if (!IsKeyboardFocusWithin && IsRecording)
            StopRecording(); // clicked elsewhere, or the window lost activation
    }

    private static void OnGestureChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var recorder = (ShortcutRecorder)d;
        if (!recorder.IsRecording)
            recorder.ShowGesture();
    }

    private static void OnDisplayTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (UIElementAutomationPeer.FromElement((ShortcutRecorder)d) is not ShortcutRecorderAutomationPeer peer)
            return;
        peer.RaisePropertyChangedEvent(ValuePatternIdentifiers.ValueProperty, e.OldValue as string ?? string.Empty,
            e.NewValue as string ?? string.Empty);
        peer.RaisePropertyChangedEvent(AutomationElementIdentifiers.NameProperty, string.Empty, peer.GetName());
    }

    private void StopRecording()
    {
        SetCurrentValue(IsRecordingProperty, false);
        ShowGesture();
    }

    private void ShowGesture()
    {
        _showingHint = false;
        SetValue(DisplayTextPropertyKey, Gesture?.DisplayText ?? EmptyText);
    }

    /// <summary>The modifiers held now. <see cref="Keyboard.Modifiers"/> leaves out the Windows key, which shortcuts may use.</summary>
    private static ModifierKeys CurrentModifiers()
    {
        var modifiers = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
            modifiers |= ModifierKeys.Windows;
        return modifiers;
    }

    /// <summary>The prompt, or the modifiers held so far ("Ctrl + Alt + …").</summary>
    private void ShowHeld(ModifierKeys modifiers)
    {
        _showingHint = false;
        SetValue(DisplayTextPropertyKey, modifiers == ModifierKeys.None ? PromptText : HotkeyGesture.ModifiersText(modifiers) + "…");
    }

    private sealed class ShortcutRecorderAutomationPeer : FrameworkElementAutomationPeer, IInvokeProvider, IValueProvider
    {
        public ShortcutRecorderAutomationPeer(ShortcutRecorder owner)
            : base(owner)
        {
        }

        public bool IsReadOnly => true;

        public string Value => Recorder.DisplayText;

        private ShortcutRecorder Recorder => (ShortcutRecorder)Owner;

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface is PatternInterface.Invoke or PatternInterface.Value ? this : base.GetPattern(patternInterface);

        public void Invoke()
        {
            if (!IsEnabled())
                throw new ElementNotEnabledException();
            Recorder.Focus();
            Recorder.StartRecording();
        }

        public void SetValue(string value) =>
            throw new InvalidOperationException("Record a shortcut by pressing it while the recorder has focus.");

        protected override string GetClassNameCore() => nameof(ShortcutRecorder);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        /// <summary>"Noise control shortcut: Ctrl + Alt + N" — the value read with the name, like a settings row.</summary>
        protected override string GetNameCore()
        {
            var name = base.GetNameCore();
            return string.IsNullOrEmpty(name) ? Recorder.DisplayText : $"{name}: {Recorder.DisplayText}";
        }

        // The label is in the name; exposing the inner TextBlock too would make screen readers read it twice.
        protected override List<AutomationPeer> GetChildrenCore() => new();
    }
}
