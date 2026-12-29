using System;
using System.Collections.Generic;
using System.Globalization;
using Weft.Input;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Native.Sdl;
using Weft.Native.Tests;
using Weft.Platform;
using Weft.Reflection;
using Xunit;

namespace Weft.UI.Tests;

[Collection("gpu")]
public sealed unsafe class UiNavigationTests
{
    private const string MenuRml = """
        <!DOCTYPE html><body>
          <button id="b1" style="display: block; width: 120px; height: 24px; margin: 4px 0;">One</button>
          <button id="b2" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Two</button>
          <button id="b3" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Three</button>
          <input id="slider" type="range" min="0" max="10" step="1" value="5" style="display: block; width: 120px; height: 20px; margin: 4px 0;"/>
          <select id="choice" style="display: block; width: 120px; height: 24px; margin: 4px 0;">
            <option value="a">A</option>
            <option value="b">B</option>
            <option value="c">C</option>
          </select>
          <button id="b4" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Four</button>
        </body>
        """;

    private static uint AttachVirtualGamepad(string name = "Test Pad")
    {
        byte[] utf8 = Utf8.ToZeroTerminated(name);
        fixed (byte* namePtr = utf8)
        {
            VirtualJoystickDesc desc = default;
            desc.Version = (uint)sizeof(VirtualJoystickDesc);
            desc.Type = (ushort)JoystickType.Gamepad;
            desc.Naxes = 6;
            desc.Nbuttons = 15;
            desc.Name = namePtr;
            uint id = SDL.AttachVirtualJoystick(&desc);
            Assert.NotEqual(0u, id);
            return id;
        }
    }

    private static void PushKey(Scancode scancode, bool down, bool repeat = false)
    {
        Event e = default;
        e.Type = (uint)(down ? EventType.KeyDown : EventType.KeyUp);
        e.Key.Scancode = scancode;
        e.Key.Down = down;
        e.Key.Repeat = repeat;
        Assert.True(SDL.PushEvent(&e));
    }

    private static float SliderValue(UiElement slider) =>
        float.Parse(slider.GetAttribute("value") ?? "0", CultureInfo.InvariantCulture);

    [Fact]
    public void FirstFocusFollowsAutofocusSkipsDisabledAndRespectsLastInputDevice()
    {
        using var rig = new UiRig(400, 300);

        UiElement plain = rig.Ui.LoadDocumentText(MenuRml)!;
        plain.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(plain.ById("b1")!.HasPseudoClass("focus"));
        Assert.True(plain.ById("b1")!.HasPseudoClass("focus-visible"));
        plain.Close();
        rig.Ui.Update(0.016f);

        UiElement withAutofocus = rig.Ui.LoadDocumentText("""
            <!DOCTYPE html><body>
              <button id="b1" style="display: block; width: 120px; height: 24px;">One</button>
              <button id="b2" autofocus="" style="display: block; width: 120px; height: 24px;">Two</button>
            </body>
            """)!;
        withAutofocus.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(withAutofocus.ById("b2")!.HasPseudoClass("focus"));
        withAutofocus.Close();
        rig.Ui.Update(0.016f);

        UiElement withDisabled = rig.Ui.LoadDocumentText("""
            <!DOCTYPE html><body>
              <button id="b1" disabled="" style="display: block; width: 120px; height: 24px;">Off</button>
              <button id="b2" style="display: block; width: 120px; height: 24px;">On</button>
            </body>
            """)!;
        withDisabled.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(withDisabled.ById("b2")!.HasPseudoClass("focus"));
        withDisabled.Close();
        rig.Ui.Update(0.016f);

        // Moving the mouse makes the next modal hide :focus-visible; a key clears it, and a duplicate MouseMove at the same position does not set it again.
        rig.Ui.MouseMove(10, 10);
        UiElement mouseOpened = rig.Ui.LoadDocumentText(MenuRml)!;
        mouseOpened.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(mouseOpened.ById("b1")!.HasPseudoClass("focus"));
        Assert.False(mouseOpened.ById("b1")!.HasPseudoClass("focus-visible"));
        mouseOpened.Close();
        rig.Ui.Update(0.016f);

        rig.Ui.Key(ArKey.Tab, true);
        rig.Ui.Key(ArKey.Tab, false);
        rig.Ui.MouseMove(10, 10);
        UiElement keyOpened = rig.Ui.LoadDocumentText(MenuRml)!;
        keyOpened.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(keyOpened.ById("b1")!.HasPseudoClass("focus-visible"));
    }

    [Fact]
    public void NavigateDrivesButtonsSliderSelectCancelPageAndScroll()
    {
        using var rig = new UiRig(400, 300);
        UiElement doc = rig.Ui.LoadDocumentText(MenuRml)!;
        int clicks = 0;
        int cancels = 0;
        var pages = new List<double>();
        doc.ById("b2")!.Listen("click", new Handler(_ => clicks++));
        doc.Listen("cancel", new Handler(_ => cancels++));
        doc.Listen("page", new Handler(e => pages.Add(e.GetNumber("direction"))));

        doc.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(doc.ById("b1")!.HasPseudoClass("focus"));

        // Arrows move through buttons, Accept clicks the focused one.
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(doc.ById("b2")!.HasPseudoClass("focus"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Accept));
        Assert.Equal(1, clicks);

        // Slider adjusts with Left / Right.
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(doc.ById("b3")!.HasPseudoClass("focus"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        UiElement slider = doc.ById("slider")!;
        Assert.True(slider.HasPseudoClass("focus"));
        Assert.Equal(5f, SliderValue(slider));
        Assert.True(rig.Ui.Navigate(UiNavigation.Right));
        Assert.Equal(6f, SliderValue(slider));
        Assert.True(rig.Ui.Navigate(UiNavigation.Left));
        Assert.Equal(5f, SliderValue(slider));

        // Closed select is passed by Up / Down without changing its value.
        UiElement choice = doc.ById("choice")!;
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(choice.HasPseudoClass("focus"));
        Assert.Equal("a", choice.GetAttribute("value"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(doc.ById("b4")!.HasPseudoClass("focus"));
        Assert.Equal("a", choice.GetAttribute("value"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Up));
        Assert.True(choice.HasPseudoClass("focus"));
        Assert.Equal("a", choice.GetAttribute("value"));

        // Open select changes by Up / Down; Cancel closes only the list, the next Cancel fires the cancel event.
        Assert.True(rig.Ui.Navigate(UiNavigation.Accept));
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(choice.HasPseudoClass("focus"));
        Assert.Equal("b", choice.GetAttribute("value"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Cancel));
        Assert.Equal(0, cancels);
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(doc.ById("b4")!.HasPseudoClass("focus"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Cancel));
        Assert.Equal(1, cancels);

        // Page events carry direction -1 and 1.
        Assert.True(rig.Ui.Navigate(UiNavigation.PreviousPage));
        Assert.True(rig.Ui.Navigate(UiNavigation.NextPage));
        Assert.Equal([-1.0, 1.0], pages);
    }

    [Fact]
    public void ScrollFocusedMovesTheNearestScrollableBox()
    {
        using var rig = new UiRig(400, 300);
        UiElement doc = rig.Ui.LoadDocumentText("""
            <!DOCTYPE html><body>
              <div id="box" style="width: 160px; height: 50px; overflow: auto;">
                <button id="inside" style="display: block; width: 120px; height: 24px;">Top</button>
                <div style="height: 240px;"></div>
              </div>
            </body>
            """)!;
        doc.ShowModal();
        rig.Ui.Update(0.016f);

        float beforeY = doc.ById("inside")!.Rect().Y;
        Assert.True(rig.Ui.ScrollFocused(0f, 60f));
        rig.Ui.Update(0.016f);
        Assert.True(doc.ById("inside")!.Rect().Y < beforeY);
    }

    [Fact]
    public void PlainDocumentDoesNotMoveFocusByTabOrArrows()
    {
        using var rig = new UiRig(400, 300);
        UiElement hud = rig.Show("""
            <!DOCTYPE html><body>
              <button id="h1" style="display: block; width: 120px; height: 24px;">One</button>
              <button id="h2" style="display: block; width: 120px; height: 24px;">Two</button>
            </body>
            """);

        Assert.False(rig.Ui.WantsNavigation);
        Assert.False(rig.Ui.Navigate(UiNavigation.Down));

        rig.Ui.Key(ArKey.Tab, true);
        rig.Ui.Key(ArKey.Tab, false);
        rig.Ui.Key(ArKey.Down, true);
        rig.Ui.Key(ArKey.Down, false);
        Assert.False(hud.ById("h2")!.HasPseudoClass("focus"));
    }

    [Fact]
    public void WantsNavigationLastsUntilUpdateAndStackedModalsRestoreFocus()
    {
        using var rig = new UiRig(400, 300);
        UiElement first = rig.Ui.LoadDocumentText("""
            <!DOCTYPE html><body>
              <button id="f1" style="display: block; width: 120px; height: 24px;">F1</button>
              <button id="f2" style="display: block; width: 120px; height: 24px;">F2</button>
            </body>
            """)!;
        UiElement second = rig.Ui.LoadDocumentText("""
            <!DOCTYPE html><body>
              <button id="s1" style="display: block; width: 120px; height: 24px;">S1</button>
              <button id="s2" style="display: block; width: 120px; height: 24px;">S2</button>
            </body>
            """)!;

        Assert.False(rig.Ui.WantsNavigation);
        first.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(rig.Ui.WantsNavigation);
        Assert.True(first.ById("f1")!.HasPseudoClass("focus"));

        second.ShowModal();
        rig.Ui.Update(0.016f);
        Assert.True(second.ById("s1")!.HasPseudoClass("focus"));
        Assert.True(rig.Ui.Navigate(UiNavigation.Down));
        Assert.True(second.ById("s2")!.HasPseudoClass("focus"));
        Assert.False(first.ById("f2")!.HasPseudoClass("focus"));

        second.Hide();
        rig.Ui.Update(0.016f);
        Assert.True(rig.Ui.WantsNavigation);
        Assert.True(first.ById("f1")!.HasPseudoClass("focus"));

        first.Hide();
        Assert.True(rig.Ui.WantsNavigation); // stays true for the rest of the frame
        rig.Ui.Update(0.016f);
        Assert.False(rig.Ui.WantsNavigation);
    }

    [Fact]
    public void LuauShowModalSetsWantsNavigation()
    {
        using var rig = new ScriptedRig(400, 300);
        IReadOnlyList<Value> result = rig.Run("""
            local doc = ui:load_document_text("<!DOCTYPE html><body><button id='ok'>OK</button></body>")
            doc:show_modal()
            local open = ui.wants_navigation
            ui:update(0.016)
            doc:hide()
            local closing = ui.wants_navigation
            ui:update(0.016)
            local closed = ui.wants_navigation
            return open, closing, closed
            """);

        Assert.True(result[0].ToBool());
        Assert.True(result[1].ToBool());
        Assert.False(result[2].ToBool());
    }

    [Fact]
    public void VirtualGamepadDrivesRepeatsIgnoresAlreadyHeldAndStopsOnUnplug()
    {
        NativeRequirements.Require(typeof(SDL).Assembly, "SDL3");
        PlatformHost.Initialize("dummy");
        uint id = 0;
        try
        {
            using var rig = new UiRig(400, 300);
            double now = 0;
            using var uiInput = new UiInput(rig.Ui, 0) { Clock = () => now };
            var router = new InputActionRouter();
            using var devices = new InputDevices(router);

            id = AttachVirtualGamepad();
            PlatformHost.PumpEvents();
            Joystick* joy = SDL.GetJoystickFromID(id);
            Assert.NotEqual(nint.Zero, (nint)joy);

            // A direction held before the menu opens does nothing until released and pressed again.
            Assert.True(SDL.SetJoystickVirtualButton(joy, (int)GamepadButton.DpadDown, true));
            PlatformHost.PumpEvents();

            UiElement doc = rig.Ui.LoadDocumentText("""
                <!DOCTYPE html><body>
                  <button id="b1" style="display: block; width: 120px; height: 24px; margin: 4px 0;">One</button>
                  <button id="b2" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Two</button>
                  <button id="b3" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Three</button>
                  <button id="b4" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Four</button>
                  <button id="b5" style="display: block; width: 120px; height: 24px; margin: 4px 0;">Five</button>
                </body>
                """)!;
            doc.ShowModal();
            rig.Ui.Update(0.016f);
            Assert.True(doc.ById("b1")!.HasPseudoClass("focus"));

            now = 1.0;
            uiInput.Update(null);
            Assert.True(doc.ById("b1")!.HasPseudoClass("focus"));

            // Releasing and pressing again moves immediately, then repeats after 0.4 s and every 0.1 s.
            Assert.True(SDL.SetJoystickVirtualButton(joy, (int)GamepadButton.DpadDown, false));
            PlatformHost.PumpEvents();
            now = 2.0;
            Assert.True(SDL.SetJoystickVirtualButton(joy, (int)GamepadButton.DpadDown, true));
            PlatformHost.PumpEvents();
            Assert.True(doc.ById("b2")!.HasPseudoClass("focus"));

            now = 2.39;
            uiInput.Update(null);
            Assert.True(doc.ById("b2")!.HasPseudoClass("focus"));

            now = 2.401;
            uiInput.Update(null);
            Assert.True(doc.ById("b3")!.HasPseudoClass("focus"));

            now = 2.49;
            uiInput.Update(null);
            Assert.True(doc.ById("b3")!.HasPseudoClass("focus"));

            now = 2.502;
            uiInput.Update(null);
            Assert.True(doc.ById("b4")!.HasPseudoClass("focus"));

            // Unplugging the pad while held stops the repeat before reaching b5.
            SDL.DetachVirtualJoystick(id);
            id = 0;
            PlatformHost.PumpEvents();
            now = 3.5;
            uiInput.Update(null);
            Assert.True(doc.ById("b4")!.HasPseudoClass("focus"));

            // A menu that a button of a gamepad opens shows the focus, also right after the mouse moved.
            doc.Close();
            rig.Ui.Update(0.016f);
            id = AttachVirtualGamepad();
            PlatformHost.PumpEvents();
            rig.Ui.MouseMove(30, 200);
            Assert.True(SDL.SetJoystickVirtualButton(SDL.GetJoystickFromID(id), (int)GamepadButton.Start, true));
            PlatformHost.PumpEvents();
            UiElement opened = rig.Ui.LoadDocumentText(MenuRml)!;
            opened.ShowModal();
            Assert.True(opened.ById("b1")!.HasPseudoClass("focus-visible"));
        }
        finally
        {
            if (id != 0)
            {
                SDL.DetachVirtualJoystick(id);
                PlatformHost.PumpEvents();
            }

            PlatformHost.Shutdown();
        }
    }

    [Fact]
    public void EscapeCancelsModalAndSuspendedBlocksKeysAndPads()
    {
        NativeRequirements.Require(typeof(SDL).Assembly, "SDL3");
        PlatformHost.Initialize("dummy");
        try
        {
            using var rig = new UiRig(400, 300);
            bool suspended = false;
            using var uiInput = new UiInput(rig.Ui, 0) { Suspended = () => suspended };

            UiElement doc = rig.Ui.LoadDocumentText("""
                <!DOCTYPE html><body>
                  <button id="b1" style="display: block; width: 120px; height: 24px;">One</button>
                </body>
                """)!;
            int cancels = 0;
            int keyDowns = 0;
            int keyUps = 0;
            doc.Listen("cancel", new Handler(_ => cancels++));
            doc.Listen("keydown", new Handler(_ => keyDowns++));
            doc.Listen("keyup", new Handler(_ => keyUps++));
            doc.ShowModal();
            rig.Ui.Update(0.016f);

            PushKey(Scancode.Escape, true);
            PushKey(Scancode.Escape, true, repeat: true);
            PushKey(Scancode.Escape, false);
            PlatformHost.PumpEvents();
            Assert.Equal(1, cancels);
            Assert.Equal(0, keyDowns);
            Assert.Equal(0, keyUps);

            // While suspended, Escape neither cancels nor reaches the UI, even when released after resuming.
            suspended = true;
            PushKey(Scancode.Escape, true);
            PlatformHost.PumpEvents();
            suspended = false;
            PushKey(Scancode.Escape, false);
            PlatformHost.PumpEvents();
            Assert.Equal(1, cancels);
            Assert.Equal(0, keyDowns);
            Assert.Equal(0, keyUps);

            // A click that is taken as a binding does not press the button under the pointer.
            int clicks = 0;
            doc.ById("b1")!.Listen("click", new Handler(_ => clicks++));
            (float X, float Y, float Width, float Height) at = doc.ById("b1")!.Rect();
            void Click()
            {
                Event e = default;
                e.Type = (uint)EventType.MouseButtonDown;
                e.Button.Button = 1;
                e.Button.Down = true;
                e.Button.X = at.X + 5;
                e.Button.Y = at.Y + 5;
                Assert.True(SDL.PushEvent(&e));
                PlatformHost.PumpEvents();
                suspended = false;
                e.Type = (uint)EventType.MouseButtonUp;
                e.Button.Down = false;
                Assert.True(SDL.PushEvent(&e));
                PlatformHost.PumpEvents();
            }

            suspended = true;
            Click();
            Assert.Equal(0, clicks);
            Click();
            Assert.Equal(1, clicks);
        }
        finally
        {
            PlatformHost.Shutdown();
        }
    }
}
