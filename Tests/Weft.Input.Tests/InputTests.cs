using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Weft.Interop;
using Weft.Native.Sdl;
using Weft.Native.Tests;
using Weft.Platform;
using Weft.Reflection;
using Xunit;
using SDL = Weft.Native.Sdl.SDL;

namespace Weft.Input.Tests;

public class BindingTests
{
    [Theory]
    [InlineData("W", "W", Modifiers.None, Trigger.Press)]
    [InlineData("Shift+Tab", "Tab", Modifiers.Shift, Trigger.Press)]
    [InlineData("hold ctrl+alt+V", "V", Modifiers.Ctrl | Modifiers.Alt, Trigger.Hold)]
    [InlineData("Double Shift", "Shift", Modifiers.None, Trigger.DoubleTap)]
    [InlineData("mouse wheel up", "Mouse Wheel Up", Modifiers.None, Trigger.Press)]
    [InlineData("Ctrl+Mouse Left", "Mouse Left", Modifiers.Ctrl, Trigger.Press)]
    [InlineData("Joy LX-", "Joy LX-", Modifiers.None, Trigger.Press)]
    [InlineData("Hold joy a", "Joy A", Modifiers.None, Trigger.Hold)]
    [InlineData("  bracketleft ", "BracketLeft", Modifiers.None, Trigger.Press)]
    [InlineData("Stick Button 1", "Stick Button 1", Modifiers.None, Trigger.Press)]
    [InlineData("stick button 128", "Stick Button 128", Modifiers.None, Trigger.Press)]
    [InlineData("Stick Hat 1 Up", "Stick Hat 1 Up", Modifiers.None, Trigger.Press)]
    [InlineData("stick hat 4 right", "Stick Hat 4 Right", Modifiers.None, Trigger.Press)]
    [InlineData("Stick Axis 1", "Stick Axis 1", Modifiers.None, Trigger.Press)]
    [InlineData("Stick Axis 16+", "Stick Axis 16+", Modifiers.None, Trigger.Press)]
    [InlineData("Stick Axis 2-", "Stick Axis 2-", Modifiers.None, Trigger.Press)]
    [InlineData("Stick Axis 1 (Logitech G29)", "Stick Axis 1 (Logitech G29)", Modifiers.None, Trigger.Press)]
    [InlineData("Hold stick button 3 (Logitech   G29)", "Stick Button 3 (Logitech G29)", Modifiers.None, Trigger.Hold)]
    [InlineData("Double Stick Hat 2 Down (HOTAS)", "Stick Hat 2 Down (HOTAS)", Modifiers.None, Trigger.DoubleTap)]
    public void ReadsTheTextForm(string text, string input, Modifiers modifiers, Trigger trigger)
    {
        Binding binding = Binding.Parse(text);
        Assert.Equal(new Binding(input, modifiers, trigger), binding);
        Assert.Equal(binding, Binding.Parse(binding.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+")]
    [InlineData("Hold Alt+")]
    [InlineData("Mouse Thumb")]
    [InlineData("Joy Z")]
    [InlineData("Shift+Joy A")]
    [InlineData("Banana")]
    [InlineData("Ctrl+Stick Button 1")]
    [InlineData("Shift+Stick Axis 1+")]
    [InlineData("Stick Button 0")]
    [InlineData("Stick Button 129")]
    [InlineData("Stick Hat 0 Up")]
    [InlineData("Stick Hat 5 Up")]
    [InlineData("Stick Hat 1 Diagonal")]
    [InlineData("Stick Axis 0")]
    [InlineData("Stick Axis 17")]
    [InlineData("Stick Axis 1*")]
    [InlineData("Stick Foo")]
    [InlineData("Stick (Wheel)")]
    [InlineData("Stick Button 1 ()")]
    [InlineData("Stick Button 1 (   )")]
    [InlineData("Stick Button 1 (Unclosed")]
    [InlineData("Stick Button 1 Stray)")]
    [InlineData("Stick Button 1 (A|B)")]
    [InlineData("Stick Button 1 (A=B)")]
    [InlineData("Stick Button 1 (A(B))")]
    [InlineData("Joy A (Pad)")]
    public void RefusesWrongOnes(string text)
    {
        Assert.False(Binding.TryParse(text, out _, out string error));
        Assert.NotEmpty(error);
        Assert.Throws<ValueException>(() => Binding.Parse(text));
    }

    [Fact]
    public void CleansAwkwardDeviceNames()
    {
        Assert.Equal("Joystick", Binding.CleanDeviceName(null));
        Assert.Equal("Joystick", Binding.CleanDeviceName(""));
        Assert.Equal("Joystick", Binding.CleanDeviceName(" \t\r\n|()="));
        Assert.Equal("Pad v2 Pro 1 Test", Binding.CleanDeviceName("Pad (v2) | Pro = 1\t\r\n  Test  "));
        string longName = Binding.CleanDeviceName(new string('A', 40) + " " + new string('B', 40));
        Assert.Equal(64, longName.Length);
        Assert.False(longName.EndsWith(' '));
        string endsOnSpace = Binding.CleanDeviceName(new string('A', 63) + " B");
        Assert.Equal(63, endsOnSpace.Length);
    }

    [Fact]
    public void WritesModifiersInOneOrder()
    {
        Assert.Equal("Hold Ctrl+Shift+Alt+L", Binding.Parse("hold alt+shift+ctrl+l").ToString());
    }

    [Fact]
    public void EveryKeyNameRoundTripsAndHasAKey()
    {
        var seen = new HashSet<Scancode>();
        foreach (string name in KeyNames.All)
        {
            Assert.True(KeyNames.TryParse(name, out Scancode key, out string? written), name);
            Assert.Equal(name, written);
            Assert.Equal(name, KeyNames.NameOf(key));
            Assert.True(seen.Add(key), $"{name} shares a key");
            Assert.Equal(name, Binding.Parse(name).Input);
        }

        // The ranges are built from consecutive scancodes: spot-check the ends.
        Assert.Equal("Z", KeyNames.NameOf(Scancode.Z));
        Assert.Equal("1", KeyNames.NameOf(Scancode._1));
        Assert.Equal("0", KeyNames.NameOf(Scancode._0));
        Assert.Equal("F12", KeyNames.NameOf(Scancode.F12));
        Assert.Equal("F24", KeyNames.NameOf(Scancode.F24));
        Assert.Equal("Kp9", KeyNames.NameOf(Scancode.Kp9));
        Assert.Equal("Ctrl", KeyNames.NameOf(Scancode.Rctrl));
        Assert.Equal(Scancode.Lshift, Binding.Parse("Shift").Input == "Shift" && KeyNames.TryParse("Shift", out Scancode left, out _) ? left : default);
    }

    [Fact]
    public void KnowsWhichInputsAreAxes()
    {
        Assert.True(Binding.IsAxis("Joy LX-"));
        Assert.True(Binding.IsAxis("Mouse Y+"));
        Assert.True(Binding.IsAxis("Joy RT"));
        Assert.True(Binding.IsAxis("Stick Axis 1"));
        Assert.True(Binding.IsAxis("Stick Axis 1-"));
        Assert.True(Binding.IsAxis("Stick Axis 1+ (Logitech G29)"));
        Assert.True(Binding.IsAxis("Stick Axis 2 (Pedals)"));
        Assert.False(Binding.IsAxis("Joy A"));
        Assert.False(Binding.IsAxis("Mouse Left"));
        Assert.False(Binding.IsAxis("Stick Button 3"));
        Assert.False(Binding.IsAxis("Stick Button 3 (Logitech G29)"));
        Assert.False(Binding.IsAxis("Stick Hat 1 Up (Flight)"));
        Assert.False(Binding.IsAxis("Minus")); // "-" ends a stick direction only on a gamepad, joystick or the mouse
    }
}

public class ActionMapTests
{
    internal static InputActionMap Catalog()
    {
        var map = new InputActionMap();
        map.AddSituation(["world", "on_foot"]);
        map.AddSituation(["world", "vehicle", "mouse_tool"]);
        map.AddSituation(["menu"]);
        string[] moving = ["on_foot", "vehicle"];
        string[] driving = ["vehicle"];
        map.AddAction("move_forward", moving, ["W", "Joy LY-"], true);
        map.AddAction("move_left", moving, ["A", "Joy LX-"], true);
        map.AddAction("brake", driving, ["Space", "Joy LT"], true);
        map.AddAction("lower", driving, ["V", "Joy A"]);
        map.AddAction("lights", driving, ["L"]);
        map.AddAction("tip_side", driving, ["Shift+U"]);
        map.AddAction("tip_ground", driving, ["Ctrl+U"]);
        map.AddAction("unload", driving, ["U", "Joy Up"]);
        map.AddAction("camera_left", ["world"], ["Q"]);
        map.AddAction("tab_left", ["menu"], ["Q"]);
        return map;
    }

    [Fact]
    public void DefaultsClashNowhere() => Assert.Empty(Catalog().AllConflicts());

    [Fact]
    public void ClashesPerContext()
    {
        InputActionMap map = Catalog();
        // Q turns the camera walking and driving, so lowering on it would clash; the menu's Q never meets them.
        Assert.Equal(["camera_left"], map.Conflicts("lower", Binding.Parse("Q")));
        Assert.Empty(map.Conflicts("tab_left", Binding.Parse("Tab")));
        // Other modifiers or triggers are told apart; an analog action takes its input whatever they are.
        Assert.Empty(map.Conflicts("lower", Binding.Parse("Ctrl+V")));
        Assert.Empty(map.Conflicts("lower", Binding.Parse("Hold B")));
        Assert.Equal(["move_left"], map.Conflicts("lights", Binding.Parse("Ctrl+A")));

        map.SetBindings("lights", ["Q"]);
        BindingConflict conflict = Assert.Single(map.AllConflicts());
        Assert.Equal(("lights", "camera_left", "Q"), (conflict.Action, conflict.Other, conflict.Binding.ToString()));
        Assert.Equal(["lights\tcamera_left\tQ"], map.GetAllConflicts());
    }

    [Fact]
    public void WithoutSituationsContextsClashOnlyWhenTheyAreShared()
    {
        var map = new InputActionMap();
        map.AddAction("a", ["x"], ["E"]);
        map.AddAction("b", ["y"], ["E"]);
        map.AddAction("c", ["x", "z"], ["E"]);
        Assert.Equal([("a", "c")], map.AllConflicts().Select(c => (c.Action, c.Other)));
    }

    [Fact]
    public void SaveWritesWhatDiffersAndLoadReadsItBack()
    {
        InputActionMap map = Catalog();
        map.SetBindings("lights", ["Hold L", "Joy RB"]);
        map.SetBindings("lower", []);
        IReadOnlyDictionary<string, string[]> saved = map.Save();
        Assert.Equal(["Hold L", "Joy RB"], saved["lights"]);
        Assert.Empty(saved["lower"]);
        Assert.False(saved.ContainsKey("unload"));

        InputActionMap other = Catalog();
        string[] errors = other.Load(new Dictionary<string, string[]> { ["lights"] = ["Hold L", "Joy RB"], ["nope"] = ["X"], ["lower"] = ["Joy Q"] });
        Assert.Equal(["Hold L", "Joy RB"], other.GetBindings("lights"));
        Assert.Equal(2, errors.Length);
    }

    [Fact]
    public void SaveTextRoundTrips()
    {
        InputActionMap map = Catalog();
        map.SetBindings("lights", ["Hold L", "Joy RB"]);
        map.SetBindings("lower", []);
        string text = map.SaveText();
        Assert.Equal("lower = \nlights = Hold L | Joy RB\n", text);

        InputActionMap other = Catalog();
        Assert.Empty(other.LoadText("# a comment\n" + text));
        Assert.Equal(map.GetBindings("lights"), other.GetBindings("lights"));
        Assert.Empty(other.GetBindings("lower"));
        Assert.Equal(2, other.LoadText("nonsense\nghost = A").Length);
    }

    [Fact]
    public void PendingOverridesApplyWhenTheActionIsAdded()
    {
        var map = new InputActionMap();
        int raised = 0;
        map.BindingsChanged += () => raised++;

        string[] errors = map.LoadSaved(new Dictionary<string, string[]> { ["lights"] = ["Hold L", "Joy RB"], ["horn"] = ["Nonsense Key"] });
        Assert.Empty(errors);
        Assert.Equal(0, raised); // what is loaded is saved already

        map.AddAction("lights", ["vehicle"], ["L"]);
        Assert.Equal(["Hold L", "Joy RB"], map.GetBindings("lights"));
        Assert.Equal(["L"], map.GetDefaults("lights"));
        Assert.Equal(0, raised);

        // A saved binding that does not read is dropped when its action arrives (logged); the action keeps what did read, here nothing.
        map.AddAction("horn", ["vehicle"], ["H"]);
        Assert.Empty(map.GetBindings("horn"));
    }

    [Fact]
    public void SaveKeepsOverridesOfActionsThatAreNotDefined()
    {
        var map = new InputActionMap();
        map.AddAction("lights", ["vehicle"], ["L"]);
        _ = map.LoadSaved(new Dictionary<string, string[]> { ["ghost"] = ["Hold G", "Joy A"], ["lights"] = ["K"] });

        IReadOnlyDictionary<string, string[]> saved = map.Save();
        Assert.Equal(["K"], saved["lights"]);
        Assert.Equal(["Hold G", "Joy A"], saved["ghost"]);
        Assert.Equal("lights = K\nghost = Hold G | Joy A\n", map.SaveText());

        map.ResetAll(); // the defined actions go back to their defaults; a disabled mod's bindings are not the player's to lose here
        Assert.Equal(["ghost"], map.Save().Keys);
        map.AddAction("ghost", ["vehicle"], ["G"]);
        Assert.Equal(["ghost"], map.Save().Keys); // applied now, and it differs from the default G
        Assert.Equal(2, map.GetBindings("ghost").Length);
    }

    [Fact]
    public void BindingsChangedIsRaisedByEveryRebind()
    {
        InputActionMap map = Catalog();
        int raised = 0;
        map.BindingsChanged += () => raised++;

        map.SetBindings("lights", ["L"]);
        Assert.Equal(1, raised);
        map.Reset("lights");
        Assert.Equal(2, raised);
        map.ResetAll();
        Assert.Equal(3, raised);
        _ = map.Load(new Dictionary<string, string[]> { ["lights"] = ["K"] });
        Assert.Equal(4, raised);
        _ = map.LoadText("lights = J\n");
        Assert.Equal(5, raised);
        Assert.Throws<ValueException>(() => map.SetBindings("lights", ["Nonsense Key"]));
        Assert.Equal(5, raised); // a rebind that failed changed nothing
    }

    [Fact]
    public void ResetGoesBackToTheDefaults()
    {
        InputActionMap map = Catalog();
        map.SetBindings("lights", ["K"]);
        map.Reset("lights");
        Assert.Equal(["L"], map.GetBindings("lights"));
        map.SetBindings("lights", ["K"]);
        map.ResetAll();
        Assert.Equal(["L"], map.GetBindings("lights"));
    }

    [Fact]
    public void ReportsMistakesToTheScript()
    {
        InputActionMap map = Catalog();
        Assert.Throws<ValueException>(() => map.AddAction("lights", ["x"], []));
        Assert.Throws<ValueException>(() => map.AddAction("new", ["x"], ["Banana"]));
        Assert.Throws<ValueException>(() => map.SetBindings("ghost", []));
        Assert.Equal("", InputActionMap.BindingError("W"));
        Assert.Contains("unknown key", InputActionMap.BindingError("Banana"));
        Assert.Equal("Hold Shift+Tab", InputActionMap.NormalizeBinding(" hold SHIFT+tab"));
    }

    [Fact]
    public void JoystickConflictsAndSaveRoundTrip()
    {
        var map = new InputActionMap();
        map.AddAction("wheel_horn", ["vehicle"], ["Stick Button 1 (Wheel)"]);
        map.AddAction("pedal_clutch", ["vehicle"], ["Stick Button 1 (Pedals)"]);
        Assert.Empty(map.AllConflicts()); // different devices do not clash

        map.AddAction("any_button", ["vehicle"], ["Stick Button 1"]);
        Assert.Equal(["wheel_horn", "pedal_clutch"], map.Conflicts("any_button", Binding.Parse("Stick Button 1")));
        Assert.Equal(["any_button"], map.Conflicts("wheel_horn", Binding.Parse("Stick Button 1 (wheel)"))); // case-insensitive

        map.SetBindings("wheel_horn", ["Stick Axis 1- (Logitech G29)", "Hold Stick Button 3 (Logitech G29)"]);
        string text = map.SaveText();
        Assert.Contains("Stick Axis 1- (Logitech G29)", text, StringComparison.Ordinal);

        var other = new InputActionMap();
        other.AddAction("wheel_horn", ["vehicle"], ["Stick Button 1 (Wheel)"]);
        other.AddAction("pedal_clutch", ["vehicle"], ["Stick Button 1 (Pedals)"]);
        other.AddAction("any_button", ["vehicle"], ["Stick Button 1"]);
        Assert.Empty(other.LoadText(text));
        Assert.Equal(["Stick Axis 1- (Logitech G29)", "Hold Stick Button 3 (Logitech G29)"], other.GetBindings("wheel_horn"));
    }
}

public class RouterTests
{
    private static InputActionRouter Router(string[] contexts, InputActionMap? map = null) => new() { Map = map ?? ActionMapTests.Catalog(), Contexts = contexts };

    private static readonly string[] s_driving = ["world", "vehicle", "mouse_tool"];
    private static readonly string[] s_onFoot = ["world", "on_foot"];
    private static readonly string[] s_menu = ["menu"];

    [Fact]
    public void TheMapsTheRouterWasGivenEndWithIt()
    {
        InputActionMap first = ActionMapTests.Catalog();
        InputActionMap second = ActionMapTests.Catalog();
        InputActionRouter router = Router([], first);
        router.Map = second;
        Assert.False(first.IsDestroyed); // a game may put it back
        router.Map = first;

        router.Destroy();
        Assert.True(first.IsDestroyed);
        Assert.True(second.IsDestroyed);
    }

    [Fact]
    public void MotionAndTheEndOfAFrameAllocateNothing()
    {
        InputActionRouter router = Router(["on_foot", "menu"]);
        void Frame()
        {
            router.Axis("Mouse X", 3f, 0);
            router.Axis("Mouse Y", -2f, 0);
            router.Axis("Joy LX", 0.2f, 0);
            router.Axis("Joy LT", 0.1f, 0);
            _ = router.InContext("lights");
            router.EndFrame();
        }

        Frame();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Frame();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void TheMostSpecificModifiersWin()
    {
        InputActionRouter r = Router(s_driving);
        r.Press("U", Modifiers.Shift, 0);
        Assert.Equal(["tip_side"], r.Poll(0));
    }

    [Fact]
    public void TiesFireEveryMatch()
    {
        InputActionRouter r = Router(s_driving);
        r.Press("U", Modifiers.Ctrl | Modifiers.Shift, 0);
        Assert.Equal(["tip_side", "tip_ground"], r.Poll(0));
        r.Release("U", 0.1);
        r.Press("U", Modifiers.None, 1);
        Assert.Equal(["unload"], r.Poll(1));
    }

    [Fact]
    public void KeysDoWhatTheContextNeeds()
    {
        InputActionRouter r = Router(s_onFoot);
        r.Press("Q", Modifiers.None, 0);
        r.Release("Q", 0.1);
        r.Contexts = s_menu;
        r.Press("Q", Modifiers.None, 1);
        r.Press("V", Modifiers.None, 1);
        r.Press("W", Modifiers.None, 1);
        Assert.Equal(["camera_left", "tab_left"], r.Poll(1));
        Assert.Equal(0, r.GetStrength("move_forward"));
        r.Contexts = s_onFoot;
        Assert.Equal(1, r.GetStrength("move_forward"));
    }

    [Fact]
    public void AQuickReleaseFiresThePressWhenTheKeyAlsoHasAHold()
    {
        InputActionMap map = ActionMapTests.Catalog();
        map.AddAction("helper", ["vehicle"], ["Hold L"]);
        InputActionRouter r = Router(s_driving, map);

        r.Press("L", Modifiers.None, 0);
        Assert.Empty(r.Poll(0.2));
        r.Release("L", 0.25);
        Assert.Equal(["lights"], r.Poll(0.25));

        r.Press("L", Modifiers.None, 1);
        Assert.Empty(r.Poll(1.3));
        Assert.Equal(["helper"], r.Poll(1.41));
        r.Release("L", 2);
        Assert.Empty(r.Poll(2));
    }

    [Fact]
    public void ADoubleTapReplacesTwoPresses()
    {
        InputActionMap map = ActionMapTests.Catalog();
        map.AddAction("steering", ["vehicle"], ["Double L"]);
        InputActionRouter r = Router(s_driving, map);

        r.Press("L", Modifiers.None, 0);
        r.Release("L", 0.1);
        r.Press("L", Modifiers.None, 0.3);
        r.Release("L", 0.35);
        Assert.Equal(["steering"], r.Poll(1));

        // A single tap fires once the second did not come.
        r.Press("L", Modifiers.None, 2);
        r.Release("L", 2.1);
        Assert.Empty(r.Poll(2.3));
        Assert.Equal(["lights"], r.Poll(2.41));
    }

    [Fact]
    public void AnalogActionsReadKeysAndSticksPastTheDeadZone()
    {
        InputActionRouter r = Router(s_driving);
        r.Press("Space", Modifiers.Ctrl, 0);
        Assert.True(r.IsHeld("brake"));
        Assert.Empty(r.Poll(0)); // analog actions do not fire

        r.Axis("Joy LY", -0.6f, 0);
        Assert.Equal(0.5f, r.GetStrength("move_forward"), 1e-3f);
        r.Axis("Joy LY", 0.15f, 0);
        Assert.Equal(0, r.GetStrength("move_forward"));
        r.Axis("Joy LT", 1, 0);
        r.Release("Space", 0);
        Assert.True(r.IsHeld("brake"));
    }

    [Fact]
    public void TheMouseMovesInPixelsPerFrame()
    {
        InputActionMap map = ActionMapTests.Catalog();
        map.AddAction("look_right", ["world"], ["Mouse X+"], analog: true);
        InputActionRouter r = Router(s_driving, map);
        r.Axis("Mouse X", 12, 0);
        r.Axis("Mouse X", -2, 0);
        r.Axis("Mouse X", 3, 0);
        Assert.Equal(15, r.GetStrength("look_right"));
        r.EndFrame();
        Assert.Equal(0, r.GetStrength("look_right"));
    }

    [Fact]
    public void AStickPastHalfWayIsAButtonWithHysteresis()
    {
        InputActionMap map = ActionMapTests.Catalog();
        map.AddAction("next", ["vehicle"], ["Joy RX+"]);
        InputActionRouter r = Router(s_driving, map);
        r.Axis("Joy RX", 0.3f, 0);
        Assert.Empty(r.Poll(0));
        r.Axis("Joy RX", 0.7f, 0);
        r.Axis("Joy RX", 0.45f, 0.1); // still down: released below 0.4 only
        r.Axis("Joy RX", 0.9f, 0.2);
        Assert.Equal(["next"], r.Poll(0.2));
        r.Axis("Joy RX", 0, 0.3);
        r.Axis("Joy RX", 0.8f, 0.4);
        Assert.Equal(["next"], r.Poll(0.4));
    }

    [Fact]
    public void ContextChangesAndLostFocusDropWhatWasPending()
    {
        InputActionMap map = ActionMapTests.Catalog();
        map.AddAction("helper", ["vehicle"], ["Hold H"]);
        InputActionRouter r = Router(s_driving, map);
        r.Press("H", Modifiers.None, 0);
        r.Contexts = s_menu;
        Assert.Empty(r.Poll(1));
        r.Contexts = s_driving;
        r.ReleaseAll();
        r.Press("H", Modifiers.None, 2);
        r.ReleaseAll();
        Assert.Empty(r.Poll(3));
        Assert.Empty(r.GetDown());
    }

    [Fact]
    public void UpdateRaisesTheSignalAndListeningCapturesTheNextInput()
    {
        InputActionRouter r = Router(s_driving);
        var fired = new List<string>();
        var captured = new List<string>();
        r.ActionFired.Connect(fired.Add);
        r.Captured.Connect(captured.Add);

        r.Press("L", Modifiers.None, 0);
        r.Release("L", 0.1);
        r.Update(0.1);
        Assert.Equal(["lights"], fired);

        r.Listen();
        r.Press("Shift", Modifiers.None, 1); // a modifier alone does not count
        r.Press("F", Modifiers.Shift, 1);
        r.Update(1);
        Assert.Equal(["Shift+F"], captured);
        Assert.Equal(["lights"], fired); // the captured press was not routed

        r.Listen();
        r.Axis("Joy LY", -1, 2);
        r.Update(2);
        Assert.Equal(["Shift+F", "Joy LY-"], captured);
        Assert.True(r.IsGamepadLast);
    }

    [Fact]
    public void LabelsNameTheButtonsOfTheDeviceUsedLast()
    {
        InputActionMap map = ActionMapTests.Catalog();
        map.SetBindings("lower", ["V", "Joy A", "Stick Button 3 (Logitech G29)"]);
        InputActionRouter r = Router(s_driving, map);
        Assert.Equal("–", r.GetLabel("ghost"));
        r.Press("Joy A", Modifiers.None, 0);
        Assert.True(r.IsGamepadLast);
        Assert.Equal("Pad A", r.GetLabel("lower"));
        r.Press("Stick Button 3", Modifiers.None, 0);
        Assert.False(r.IsGamepadLast);
        Assert.Equal("Button 3", r.GetLabel("lower"));
        r.Press("V", Modifiers.None, 0);
        Assert.False(r.IsGamepadLast);
        Assert.Equal("V", r.GetLabel("lower")); // no video system here: the key's own name
        Assert.Equal("Hold Ctrl+Left mouse", InputActionRouter.LabelBinding("Hold Ctrl+Mouse Left"));
        Assert.Equal("Wheel up", InputActionRouter.LabelBinding("Mouse Wheel Up"));
        Assert.Equal("Mouse back", InputActionRouter.LabelBinding("Mouse Back"));
        Assert.Equal("Shift+Tab", InputActionRouter.LabelBinding("Shift+Tab"));
        Assert.Equal("Button 3", InputActionRouter.LabelBinding("Stick Button 3 (Logitech G29)"));
        Assert.Equal("Axis 1 +", InputActionRouter.LabelBinding("Stick Axis 1+"));
        Assert.Equal("Axis 1 -", InputActionRouter.LabelBinding("Stick Axis 1- (Logitech G29)"));
        Assert.Equal("Axis 1", InputActionRouter.LabelBinding("Stick Axis 1 (Pedals)"));
        Assert.Equal("Hat 1 up", InputActionRouter.LabelBinding("Stick Hat 1 Up (Flight)"));
    }

    [Fact]
    public void TheClassIsDescribedToScripts()
    {
        ClassInfo info = TypeRegistry.GetClass("InputActionRouter")!;
        Assert.NotNull(info.FindMethod("press"));
        Assert.NotNull(info.FindMethod("get_controllers"));
        Assert.NotNull(info.FindMethod("rumble"));
        Assert.NotNull(info.FindMethod("stop_rumble"));
        Assert.NotNull(info.FindProperty("last_controller"));
        Assert.NotNull(info.FindSignal("action_fired"));
        Assert.NotNull(info.FindSignal("controller_connected"));
        Assert.NotNull(info.FindSignal("controller_disconnected"));
        Assert.NotNull(info.FindProperty("contexts"));
        Assert.NotNull(TypeRegistry.GetClass("InputActionMap")!.FindMethod("add_action"));
        ClassInfo controller = TypeRegistry.GetClass("InputController")!;
        Assert.False(controller.Creatable);
        Assert.NotNull(controller.FindProperty("name"));
        Assert.NotNull(controller.FindProperty("kind"));
        Assert.NotNull(controller.FindProperty("is_connected"));
        Assert.NotNull(controller.FindProperty("can_rumble"));
        Assert.NotNull(controller.FindMethod("rumble"));
        Assert.NotNull(controller.FindMethod("rumble_triggers"));
        Assert.NotNull(controller.FindMethod("stop_rumble"));
        Assert.NotNull(controller.FindMethod("get_strength"));
        Assert.NotNull(controller.FindMethod("is_down"));
    }
}

/// <summary>SDL is process-wide state, so these run one at a time, on SDL's "dummy" video driver.</summary>
public unsafe class DeviceTests : IDisposable
{
    private readonly InputActionRouter _router;
    private readonly InputDevices _devices;

    public DeviceTests()
    {
        NativeRequirements.Require(typeof(SDL).Assembly, "SDL3");
        PlatformHost.Initialize("dummy");
        InputActionMap map = ActionMapTests.Catalog();
        map.AddAction("run", ["on_foot", "vehicle"], ["Shift"], analog: true);
        map.AddAction("shout", ["on_foot", "vehicle"], ["Shift+H"]);
        map.AddAction("hat", ["on_foot", "vehicle"], ["Joy Up"]);
        map.AddAction("zoom", ["on_foot", "vehicle"], ["Mouse Wheel Up"]);
        _router = new InputActionRouter { Map = map, Contexts = ["on_foot", "vehicle"] };
        _devices = new InputDevices(_router);
    }

    public void Dispose()
    {
        _devices.Dispose();
        PlatformHost.Shutdown();
        GC.SuppressFinalize(this);
    }

    private static void Push(Event e) => Assert.True(SDL.PushEvent(&e));

    private static void Key(Scancode key, bool down, bool repeat = false)
    {
        Event e = default;
        e.Type = (uint)(down ? EventType.KeyDown : EventType.KeyUp);
        e.Key.Scancode = key;
        e.Key.Down = down;
        e.Key.Repeat = repeat;
        Push(e);
    }

    [Fact]
    public void KeysGoByTheirPositionAndCarryTheModifiersHeld()
    {
        Key(Scancode.Lshift, true);
        Key(Scancode.H, true);
        PlatformHost.PumpEvents();
        Assert.Equal(["shout"], _router.Poll(0));
        Assert.True(_router.IsHeld("run"));
        Assert.Equal(["H", "Shift"], _router.GetDown());

        // Left and right Shift are one input: it is up when both are.
        Key(Scancode.Rshift, true);
        Key(Scancode.Lshift, false);
        PlatformHost.PumpEvents();
        Assert.True(_router.IsHeld("run"));
        Key(Scancode.Rshift, false);
        PlatformHost.PumpEvents();
        Assert.False(_router.IsHeld("run"));
    }

    [Fact]
    public void KeyRepeatIsIgnoredAndUnnamedKeysToo()
    {
        Key(Scancode.H, true);
        Key(Scancode.H, true, repeat: true);
        Key(Scancode.MediaPlay, true);
        PlatformHost.PumpEvents();
        Assert.Equal(["H"], _router.GetDown());
    }

    [Fact]
    public void ACapturedKeyboardKeepsNewPressesOutButLetsReleasesIn()
    {
        bool typing = false;
        _devices.KeyboardCaptured = () => typing;
        Key(Scancode.W, true);
        PlatformHost.PumpEvents();
        typing = true;
        Key(Scancode.A, true);
        Key(Scancode.W, false);
        PlatformHost.PumpEvents();
        Assert.Empty(_router.GetDown());
    }

    [Fact]
    public void ACapturedGamepadBlocksNewPressesLetsReleasesInAndFiltersAxes()
    {
        uint id = AttachVirtual(JoystickType.Gamepad, "Captured Pad", naxes: 6, nbuttons: 15);
        uint wheelId = AttachVirtual(JoystickType.Wheel, "Captured Wheel", naxes: 2, nbuttons: 4, nhats: 1);
        try
        {
            PlatformHost.PumpEvents();
            Joystick* joy = SDL.GetJoystickFromID(id);
            Joystick* wheel = SDL.GetJoystickFromID(wheelId);
            InputActionMap map = _router.Map!;
            map.AddAction("pad_x", ["vehicle"], ["Joy X"]);
            map.AddAction("steer_right", ["vehicle"], ["Stick Axis 1+ (Captured Wheel)"], analog: true);
            map.AddAction("hat_up", ["vehicle"], ["Stick Hat 1 Up (Captured Wheel)"]);
            map.AddAction("wheel_horn", ["vehicle"], ["Stick Button 1 (Captured Wheel)"]);

            bool captured = false;
            _devices.GamepadCaptured = () => captured;

            Assert.True(SDL.SetJoystickVirtualButton(joy, (int)GamepadButton.South, true));
            Assert.True(SDL.SetJoystickVirtualAxis(joy, (int)GamepadAxis.Lefty, (short)(32767 * -0.8f)));
            Assert.True(SDL.SetJoystickVirtualButton(wheel, 0, true));
            Assert.True(SDL.SetJoystickVirtualHat(wheel, 0, (byte)SDL.HatUp));
            Assert.True(SDL.SetJoystickVirtualAxis(wheel, 0, 0));
            Assert.True(SDL.SetJoystickVirtualAxis(wheel, 0, (short)(32767 * 0.8f)));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("lower"));
            Assert.True(_router.IsHeld("wheel_horn"));
            Assert.True(_router.IsHeld("hat_up"));
            float padBefore = _router.GetStrength("move_forward");
            float wheelBefore = _router.GetStrength("steer_right");
            Assert.True(padBefore > 0.7f);
            Assert.True(wheelBefore > 0.7f);

            captured = true;

            // New button and hat presses are blocked; existing ones release cleanly.
            Assert.True(SDL.SetJoystickVirtualButton(joy, (int)GamepadButton.West, true));
            Assert.True(SDL.SetJoystickVirtualButton(joy, (int)GamepadButton.South, false));
            Assert.True(SDL.SetJoystickVirtualButton(wheel, 1, true));
            Assert.True(SDL.SetJoystickVirtualButton(wheel, 0, false));
            Assert.True(SDL.SetJoystickVirtualHat(wheel, 0, (byte)SDL.HatRight));
            PlatformHost.PumpEvents();
            Assert.False(_router.IsHeld("lower"));
            Assert.False(_router.IsHeld("pad_x"));
            Assert.False(_router.IsHeld("wheel_horn"));
            Assert.False(_router.IsHeld("hat_up"));
            Assert.DoesNotContain("Joy X", _router.GetDown());
            Assert.DoesNotContain("Stick Button 2", _router.GetDown());
            Assert.DoesNotContain("Stick Hat 1 Right", _router.GetDown());

            // Gamepad axis: further from rest is ignored; nearer to rest is routed; crossing rest routes 0.
            Assert.True(SDL.SetJoystickVirtualAxis(joy, (int)GamepadAxis.Lefty, short.MinValue));
            PlatformHost.PumpEvents();
            Assert.Equal(padBefore, _router.GetStrength("move_forward"));

            Assert.True(SDL.SetJoystickVirtualAxis(joy, (int)GamepadAxis.Lefty, (short)(32767 * -0.5f)));
            PlatformHost.PumpEvents();
            float padHalf = _router.GetStrength("move_forward");
            Assert.True(padHalf > 0f && padHalf < padBefore);

            Assert.True(SDL.SetJoystickVirtualAxis(joy, (int)GamepadAxis.Lefty, (short)(32767 * 0.7f)));
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("move_forward"));
            Assert.DoesNotContain("Joy LY+", _router.GetDown());

            Assert.True(SDL.SetJoystickVirtualAxis(joy, (int)GamepadAxis.Lefty, (short)(32767 * -0.9f)));
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("move_forward"));

            // Joystick axis: same rules.
            Assert.True(SDL.SetJoystickVirtualAxis(wheel, 0, short.MaxValue));
            PlatformHost.PumpEvents();
            Assert.Equal(wheelBefore, _router.GetStrength("steer_right"));

            Assert.True(SDL.SetJoystickVirtualAxis(wheel, 0, (short)(32767 * 0.5f)));
            PlatformHost.PumpEvents();
            float halfway = _router.GetStrength("steer_right");
            Assert.True(halfway > 0f && halfway < wheelBefore);

            Assert.True(SDL.SetJoystickVirtualAxis(wheel, 0, (short)(32767 * -0.7f)));
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("steer_right"));
            Assert.DoesNotContain("Stick Axis 1-", _router.GetDown());

            Assert.True(SDL.SetJoystickVirtualAxis(wheel, 0, (short)(32767 * 0.9f)));
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("steer_right"));
        }
        finally
        {
            SDL.DetachVirtualJoystick(id);
            SDL.DetachVirtualJoystick(wheelId);
            PlatformHost.PumpEvents();
        }
    }

    [Fact]
    public void ListeningCapturesWhileCapturedButNotTheEventThatStartedIt()
    {
        var captured = new List<string>();
        _router.Captured.Connect(captured.Add);

        bool blockAll = true;
        _devices.KeyboardCaptured = () => blockAll;
        _devices.MouseCaptured = () => blockAll;
        _devices.GamepadCaptured = () => blockAll;

        // Direct Listen() before PumpEvents() captures the very next input even while captured.
        _router.Listen();
        Event padDown = default;
        padDown.Type = (uint)EventType.GamepadButtonDown;
        padDown.Gbutton.Button = (byte)GamepadButton.West;
        padDown.Gbutton.Down = true;
        Push(padDown);
        PlatformHost.PumpEvents();
        _router.Update(0);
        Assert.Equal(["Joy X"], captured);

        // Listen() called from an earlier RawEvent handler (like UiInput handling Accept on a "Rebind" button)
        // takes effect on the next event, not on the event that opened listening.
        bool openOnEnter = true;
        void Earlier(in Event e)
        {
            if (openOnEnter && (EventType)e.Type == EventType.KeyDown && e.Key.Scancode == Scancode.Return)
            {
                openOnEnter = false;
                _router.Listen();
            }
        }

        _devices.Dispose();
        PlatformHost.RawEvent += Earlier;
        using var ordered = new InputDevices(_router)
        {
            KeyboardCaptured = () => blockAll,
            MouseCaptured = () => blockAll,
            GamepadCaptured = () => blockAll,
        };
        try
        {
            Key(Scancode.Return, true);
            Key(Scancode.Return, false);
            PlatformHost.PumpEvents();
            _router.Update(1);
            Assert.Equal(["Joy X"], captured);

            Key(Scancode.Escape, true);
            Key(Scancode.Escape, false);
            PlatformHost.PumpEvents();
            _router.Update(2);
            Assert.Equal(["Joy X", "Escape"], captured);

            // Mouse button also reaches Listen() while captured.
            _router.Listen();
            Event mouse = default;
            mouse.Type = (uint)EventType.MouseButtonDown;
            mouse.Button.Button = 3;
            mouse.Button.Down = true;
            Push(mouse);
            PlatformHost.PumpEvents();
            _router.Update(3);
            Assert.Equal(["Joy X", "Escape", "Mouse Right"], captured);
        }
        finally
        {
            PlatformHost.RawEvent -= Earlier;
        }
    }

    [Fact]
    public void MouseButtonsMotionAndTheWheel()
    {
        Event e = default;
        e.Type = (uint)EventType.MouseButtonDown;
        e.Button.Button = 3;
        e.Button.Down = true;
        Push(e);
        e = default;
        e.Type = (uint)EventType.MouseMotion;
        e.Motion.Xrel = 4;
        Push(e);
        e = default;
        e.Type = (uint)EventType.MouseWheel;
        e.Wheel.Y = 1;
        e.Wheel.IntegerY = 1;
        Push(e);
        PlatformHost.PumpEvents();

        Assert.Equal(["Mouse Right"], _router.GetDown());
        Assert.Equal(["zoom"], _router.Poll(0));
    }

    [Theory]
    [InlineData(0.1f, 0, 0)] // a touchpad: part of a step, SDL adds them up
    [InlineData(0.3f, 1, 1)]
    [InlineData(3f, 3, 3)]
    [InlineData(-2f, -2, 0)]
    public void TheWheelGivesOnePressForEachWholeStep(float amount, int steps, int zooms)
    {
        Event e = default;
        e.Type = (uint)EventType.MouseWheel;
        e.Wheel.Y = amount;
        e.Wheel.IntegerY = steps;
        Push(e);
        PlatformHost.PumpEvents();

        Assert.Equal(zooms, _router.Poll(0).Count(action => action == "zoom"));
    }

    [Fact]
    public void AGamepadThatIsAlreadyThereIsOpened()
    {
        VirtualJoystickDesc pad = default;
        pad.Version = (uint)sizeof(VirtualJoystickDesc);
        pad.Type = (ushort)JoystickType.Gamepad;
        pad.Naxes = 6;
        pad.Nbuttons = 15;
        uint id = SDL.AttachVirtualJoystick(&pad);
        Assert.NotEqual(0u, id);
        PlatformHost.PumpEvents(); // SDL says once that it is there

        using (var second = new InputDevices(_router)) // as the editor makes them at each Play
        {
            Assert.Equal(1, second.GamepadCount);
        }

        using (var third = new InputDevices(_router))
        {
            Assert.Equal(1, third.GamepadCount);
        }

        SDL.DetachVirtualJoystick(id);
        PlatformHost.PumpEvents();
        Assert.Equal(0, _devices.GamepadCount);
    }

    [Fact]
    public void GamepadButtonsAndAxes()
    {
        Event e = default;
        e.Type = (uint)EventType.GamepadButtonDown;
        e.Gbutton.Button = (byte)GamepadButton.DpadUp;
        e.Gbutton.Down = true;
        Push(e);
        e = default;
        e.Type = (uint)EventType.GamepadAxisMotion;
        e.Gaxis.Axis = (byte)GamepadAxis.Lefty;
        e.Gaxis.Value = short.MinValue;
        Push(e);
        PlatformHost.PumpEvents();

        Assert.Equal(["unload", "hat"], _router.Poll(0)); // the catalog binds Joy Up to unload too
        Assert.Equal(1, _router.GetStrength("move_forward"));
        Assert.True(_router.IsGamepadLast);
    }

    [Fact]
    public void LosingFocusLetsGoOfEverything()
    {
        Key(Scancode.W, true);
        PlatformHost.PumpEvents();
        Assert.NotEmpty(_router.GetDown());

        Event e = default;
        e.Type = (uint)EventType.WindowFocusLost;
        Push(e);
        PlatformHost.PumpEvents();
        Assert.Empty(_router.GetDown());
        Key(Scancode.W, false); // the release of a key we already let go of changes nothing
        PlatformHost.PumpEvents();
        Assert.Empty(_router.GetDown());
    }

    [Fact]
    public void NoKeyHasALabelThatCannotBeRead()
    {
        Assert.All(KeyNames.All, name => Assert.DoesNotContain(InputActionRouter.LabelBinding(name), char.IsControl));
        Assert.Equal("Delete", InputActionRouter.LabelBinding("Delete"));
    }

    [Fact]
    public void KeyLabelsFollowTheKeyboardLayout()
    {
        // On the dummy driver's keymap (US) the key in W's place types a "w".
        Assert.Equal("W", InputActionRouter.LabelBinding("W"));
        Assert.Equal("Shift+Tab", InputActionRouter.LabelBinding("Shift+Tab"));
        Assert.Equal("Space", InputActionRouter.LabelBinding("Space"));
        Assert.Equal("Ctrl", InputActionRouter.LabelBinding("Ctrl"));
    }

    private struct RumbleLog
    {
        public ushort Low;
        public ushort High;
        public int Calls;
        public ushort TriggerLeft;
        public ushort TriggerRight;
        public int TriggerCalls;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CBool OnVirtualRumble(void* userdata, ushort low, ushort high)
    {
        var log = (RumbleLog*)userdata;
        log->Low = low;
        log->High = high;
        log->Calls++;
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static CBool OnVirtualRumbleTriggers(void* userdata, ushort left, ushort right)
    {
        var log = (RumbleLog*)userdata;
        log->TriggerLeft = left;
        log->TriggerRight = right;
        log->TriggerCalls++;
        return true;
    }

    private static uint AttachVirtual(JoystickType type, string name, ushort naxes, ushort nbuttons, ushort nhats = 0, RumbleLog* rumble = null)
    {
        byte[] utf8 = Utf8.ToZeroTerminated(name);
        fixed (byte* namePtr = utf8)
        {
            VirtualJoystickDesc desc = default;
            desc.Version = (uint)sizeof(VirtualJoystickDesc);
            desc.Type = (ushort)type;
            desc.Naxes = naxes;
            desc.Nbuttons = nbuttons;
            desc.Nhats = nhats;
            desc.Name = namePtr;
            if (rumble is not null)
            {
                desc.Userdata = rumble;
                desc.Rumble = &OnVirtualRumble;
                desc.RumbleTriggers = &OnVirtualRumbleTriggers;
            }

            uint id = SDL.AttachVirtualJoystick(&desc);
            Assert.NotEqual(0u, id);
            return id;
        }
    }

    [Fact]
    public void PlugAndUnplugAnnounceControllersAndKeepUnpluggedObjectsValid()
    {
        var connected = new List<InputController>();
        var disconnected = new List<InputController>();
        _router.ControllerConnected.Connect(connected.Add);
        _router.ControllerDisconnected.Connect(disconnected.Add);

        uint id = AttachVirtual(JoystickType.Gamepad, "Pad One", naxes: 6, nbuttons: 15);
        try
        {
            PlatformHost.PumpEvents();
            Assert.Empty(connected); // emitted from Update, not inside the SDL event
            Assert.Single(_router.GetControllers());

            _router.Update(0);
            InputController pad = Assert.Single(connected);
            Assert.Equal("Pad One", pad.Name);
            Assert.Equal(ControllerKind.Gamepad, pad.Kind);
            Assert.True(pad.IsConnected);
            Assert.Throws<ValueException>(() => pad.GetStrength("NotAnInput"));
            Assert.Throws<ValueException>(() => pad.IsDown("Hold Joy A"));

            SDL.DetachVirtualJoystick(id);
            id = 0;
            PlatformHost.PumpEvents();
            Assert.Empty(_router.GetControllers());
            Assert.False(pad.IsConnected);
            Assert.Equal(0f, pad.GetStrength("Joy A"));
            Assert.False(pad.IsDown("Joy A"));
            Assert.False(pad.Rumble(1f, 1f, 1f));
            Assert.Throws<ValueException>(() => pad.GetStrength("Joy Z"));

            _router.Update(1);
            Assert.Equal([pad], disconnected);

            // Plugging in again creates a new object.
            id = AttachVirtual(JoystickType.Gamepad, "Pad One", naxes: 6, nbuttons: 15);
            PlatformHost.PumpEvents();
            _router.Update(2);
            Assert.Equal(2, connected.Count);
            Assert.NotSame(pad, connected[1]);
        }
        finally
        {
            if (id != 0)
            {
                SDL.DetachVirtualJoystick(id);
                PlatformHost.PumpEvents();
            }
        }
    }

    [Fact]
    public void RumbleReachesDeviceAndStopsOnFocusLossAndDispose()
    {
        RumbleLog* log = (RumbleLog*)NativeMemory.AllocZeroed((nuint)sizeof(RumbleLog));
        uint id = 0;
        try
        {
            id = AttachVirtual(JoystickType.Gamepad, "Rumble Pad", naxes: 6, nbuttons: 15, rumble: log);
            PlatformHost.PumpEvents();
            var router = new InputActionRouter { Contexts = ["vehicle"] };
            using (var devices = new InputDevices(router))
            {
                // Already plugged in: present immediately and announced on first Update.
                var announced = new List<InputController>();
                router.ControllerConnected.Connect(announced.Add);
                InputController pad = Assert.Single(router.GetControllers());
                router.Update(0);
                Assert.Equal([pad], announced);

                Assert.True(router.Rumble(float.NaN, 2f, 5f)); // falls back to first connected gamepad
                Assert.Equal((ushort)0, log->Low);
                Assert.Equal(ushort.MaxValue, log->High);

                Assert.True(pad.Rumble(0.5f, 0.25f, 2f));
                Assert.Equal((ushort)32768, log->Low); // Round(0.5 * 65535) == 32768
                Assert.True(pad.RumbleTriggers(1f, 0f, 1f));
                Assert.Equal(ushort.MaxValue, log->TriggerLeft);
                Assert.Equal((ushort)0, log->TriggerRight);

                Event lost = default;
                lost.Type = (uint)EventType.WindowFocusLost;
                Push(lost);
                PlatformHost.PumpEvents();
                Assert.Equal((ushort)0, log->Low);
                Assert.Equal((ushort)0, log->High);
                Assert.Equal((ushort)0, log->TriggerLeft);
                Assert.Equal((ushort)0, log->TriggerRight);

                Assert.True(pad.Rumble(1f, 1f, 5f));
                Assert.Equal(ushort.MaxValue, log->Low);
                Assert.True(pad.Rumble(1f, 1f, 0f)); // no time at all: silent, not endless
                Assert.Equal((ushort)0, log->Low);
                Assert.True(pad.Rumble(1f, 1f, 5f));
            }

            // Dispose stopped rumble.
            Assert.Equal((ushort)0, log->Low);
            Assert.Equal((ushort)0, log->High);
        }
        finally
        {
            if (id != 0)
            {
                SDL.DetachVirtualJoystick(id);
                PlatformHost.PumpEvents();
            }

            NativeMemory.Free(log);
        }
    }

    [Fact]
    public void TwoGamepadsKeepAxesAndButtonsApartAndUnplugReleasesPushedStick()
    {
        uint id1 = AttachVirtual(JoystickType.Gamepad, "Pad A", naxes: 6, nbuttons: 15);
        uint id2 = AttachVirtual(JoystickType.Gamepad, "Pad B", naxes: 6, nbuttons: 15);
        try
        {
            PlatformHost.PumpEvents();
            InputController[] pads = _router.GetControllers();
            Assert.Equal(2, pads.Length);

            Joystick* j1 = SDL.GetJoystickFromID(id1);
            Joystick* j2 = SDL.GetJoystickFromID(id2);

            // Pad 1 pushes left stick up; idle Pad 2 does not reset it.
            Assert.True(SDL.SetJoystickVirtualAxis(j1, (int)GamepadAxis.Lefty, short.MinValue));
            Assert.True(SDL.SetJoystickVirtualAxis(j2, (int)GamepadAxis.Lefty, 0));
            PlatformHost.PumpEvents();

            Assert.Equal(1f, _router.GetStrength("move_forward"));
            Assert.Equal(1f, pads[0].GetStrength("Joy LY-"));
            Assert.Equal(0f, pads[1].GetStrength("Joy LY-"));
            Assert.Same(pads[0], _router.LastController);

            // Both press Joy A; releasing only Pad 1 keeps the action held until Pad 2 lets go.
            Assert.True(SDL.SetJoystickVirtualButton(j1, (int)GamepadButton.South, true));
            Assert.True(SDL.SetJoystickVirtualButton(j2, (int)GamepadButton.South, true));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("lower"));
            Assert.True(pads[0].IsDown("Joy A"));
            Assert.True(pads[1].IsDown("Joy A"));

            Assert.True(SDL.SetJoystickVirtualButton(j1, (int)GamepadButton.South, false));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("lower"));

            Assert.True(SDL.SetJoystickVirtualButton(j2, (int)GamepadButton.South, false));
            PlatformHost.PumpEvents();
            Assert.False(_router.IsHeld("lower"));

            // Unplugging Pad 1 while its stick is pushed releases the axis and clears LastController.
            Assert.True(SDL.SetJoystickVirtualButton(j1, (int)GamepadButton.South, true));
            PlatformHost.PumpEvents();
            Assert.Same(pads[0], _router.LastController);
            SDL.DetachVirtualJoystick(id1);
            id1 = 0;
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("move_forward"));
            Assert.False(_router.IsHeld("lower"));
            Assert.Null(_router.LastController);
        }
        finally
        {
            if (id1 != 0)
            {
                SDL.DetachVirtualJoystick(id1);
            }

            if (id2 != 0)
            {
                SDL.DetachVirtualJoystick(id2);
            }

            PlatformHost.PumpEvents();
        }
    }

    [Fact]
    public void WheelUsesJoystickModeWithCenteredAndEndRestingAxesAndDeviceBindings()
    {
        InputActionMap map = _router.Map!;
        map.AddAction("steer_right", ["vehicle"], ["Stick Axis 1+ (Logitech G29)"], analog: true);
        map.AddAction("throttle", ["vehicle"], ["Stick Axis 2 (Logitech G29)"], analog: true);
        map.AddAction("other_throttle", ["vehicle"], ["Stick Axis 2 (Other Pedals)"], analog: true);
        map.AddAction("horn", ["vehicle"], ["Stick Button 1"]);
        map.AddAction("hat_up", ["vehicle"], ["Stick Hat 1 Up (Logitech G29)"]);

        uint wheelId = AttachVirtual(JoystickType.Wheel, "Logitech G29", naxes: 3, nbuttons: 4, nhats: 1); // SDL takes the axes of a device with two for a centred stick
        uint secondId = AttachVirtual(JoystickType.Unknown, "Other Pedals", naxes: 2, nbuttons: 4, nhats: 0);
        try
        {
            PlatformHost.PumpEvents();
            Assert.Equal(0, _devices.GamepadCount);
            Assert.Equal(2, _devices.JoystickCount);
            InputController wheel = _router.GetControllers()[0];
            InputController pedals = _router.GetControllers()[1];
            Assert.Equal(ControllerKind.Wheel, wheel.Kind);
            Assert.Equal(ControllerKind.Joystick, pedals.Kind);

            Joystick* wheelJoy = SDL.GetJoystickFromID(wheelId);
            Joystick* pedalJoy = SDL.GetJoystickFromID(secondId);

            // The first value is where an axis rests: the wheel in the middle, the pedal at its low end.
            Assert.True(SDL.SetJoystickVirtualAxis(wheelJoy, 0, 0));
            Assert.True(SDL.SetJoystickVirtualAxis(wheelJoy, 1, short.MinValue));
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("throttle"));

            // Steer right 0.5 (centred dead zone 0.05) and press pedal 0.03 (end dead zone 0.02).
            Assert.True(SDL.SetJoystickVirtualAxis(wheelJoy, 0, (short)(32767 * 0.5f)));
            Assert.True(SDL.SetJoystickVirtualAxis(wheelJoy, 1, (short)(short.MinValue + (65535 * 0.03f))));
            PlatformHost.PumpEvents();
            Assert.True(_router.GetStrength("steer_right") > 0.4f);
            Assert.True(_router.GetStrength("throttle") > 0f);
            Assert.Equal(0f, _router.GetStrength("other_throttle"));
            Assert.False(_router.IsGamepadLast);

            // Within the centred 0.05 dead zone the steering reads 0.
            Assert.True(SDL.SetJoystickVirtualAxis(wheelJoy, 0, (short)(32767 * 0.03f)));
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("steer_right"));

            // Diagonal hat sends both directions; Listen captures with device name.
            var captured = new List<string>();
            _router.Captured.Connect(captured.Add);
            _router.Listen();
            Assert.True(SDL.SetJoystickVirtualButton(wheelJoy, 0, true));
            PlatformHost.PumpEvents();
            _router.Update(0);
            Assert.Equal(["Stick Button 1 (Logitech G29)"], captured);
            Assert.Equal(["Stick Button 1"], _router.GetDown());
            Assert.True(SDL.SetJoystickVirtualButton(pedalJoy, 0, true));
            Assert.True(SDL.SetJoystickVirtualButton(wheelJoy, 0, false));
            PlatformHost.PumpEvents();
            Assert.Equal(["Stick Button 1"], _router.GetDown()); // the pedals still hold theirs
            Assert.True(SDL.SetJoystickVirtualButton(pedalJoy, 0, false));
            PlatformHost.PumpEvents();
            Assert.Empty(_router.GetDown());

            // Shared button across two devices stays held until both release.
            Assert.True(SDL.SetJoystickVirtualButton(wheelJoy, 0, true));
            Assert.True(SDL.SetJoystickVirtualButton(pedalJoy, 0, true));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("horn"));
            Assert.True(SDL.SetJoystickVirtualButton(wheelJoy, 0, false));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("horn"));
            Assert.True(SDL.SetJoystickVirtualButton(pedalJoy, 0, false));
            PlatformHost.PumpEvents();
            Assert.False(_router.IsHeld("horn"));

            Assert.True(SDL.SetJoystickVirtualHat(wheelJoy, 0, (byte)SDL.HatRightup));
            PlatformHost.PumpEvents();
            Assert.True(wheel.IsDown("Stick Hat 1 Up"));
            Assert.True(wheel.IsDown("Stick Hat 1 Right"));
            Assert.True(_router.IsHeld("hat_up"));
            Assert.True(SDL.SetJoystickVirtualHat(wheelJoy, 0, (byte)SDL.HatCentered));
            PlatformHost.PumpEvents();
            Assert.False(wheel.IsDown("Stick Hat 1 Up"));
            Assert.False(wheel.IsDown("Stick Hat 1 Right"));

            // A lever left half open reads the same after the window lost the focus and got it back.
            Assert.True(SDL.SetJoystickVirtualAxis(wheelJoy, 1, 0));
            PlatformHost.PumpEvents();
            float open = _router.GetStrength("throttle");
            Assert.InRange(open, 0.45f, 0.55f);
            Event focus = default;
            focus.Type = (uint)EventType.WindowFocusLost;
            Push(focus);
            PlatformHost.PumpEvents();
            Assert.Equal(0f, _router.GetStrength("throttle"));
            focus.Type = (uint)EventType.WindowFocusGained;
            Push(focus);
            PlatformHost.PumpEvents();
            Assert.Equal(open, _router.GetStrength("throttle"));
        }
        finally
        {
            SDL.DetachVirtualJoystick(wheelId);
            SDL.DetachVirtualJoystick(secondId);
            PlatformHost.PumpEvents();
        }
    }

    [Fact]
    public void TwoDevicesWithTheSameNameBothMatchAndAwkwardNamesAreCleaned()
    {
        InputActionMap map = _router.Map!;
        map.AddAction("same_name", ["vehicle"], ["Stick Button 2 (Twin Pad)"]);
        uint id1 = AttachVirtual(JoystickType.Unknown, "  Twin (Pad) | ", naxes: 0, nbuttons: 4);
        uint id2 = AttachVirtual(JoystickType.Unknown, "Twin Pad", naxes: 0, nbuttons: 4);
        try
        {
            PlatformHost.PumpEvents();
            InputController[] list = _router.GetControllers();
            Assert.Equal(2, list.Length);
            Assert.Equal("Twin Pad", list[0].Name);
            Assert.Equal("Twin Pad", list[1].Name);

            Joystick* j1 = SDL.GetJoystickFromID(id1);
            Joystick* j2 = SDL.GetJoystickFromID(id2);
            Assert.True(SDL.SetJoystickVirtualButton(j1, 1, true));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("same_name"));

            Assert.True(SDL.SetJoystickVirtualButton(j2, 1, true));
            Assert.True(SDL.SetJoystickVirtualButton(j1, 1, false));
            PlatformHost.PumpEvents();
            Assert.True(_router.IsHeld("same_name"));

            Assert.True(SDL.SetJoystickVirtualButton(j2, 1, false));
            PlatformHost.PumpEvents();
            Assert.False(_router.IsHeld("same_name"));
        }
        finally
        {
            SDL.DetachVirtualJoystick(id1);
            SDL.DetachVirtualJoystick(id2);
            PlatformHost.PumpEvents();
        }
    }
}
