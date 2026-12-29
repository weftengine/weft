using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Weft.Reflection;

namespace Weft.Scripting.Tests;

public enum Mood
{
    Calm,
    Angry,
    VeryHappy,
}

[Flags]
public enum Traits
{
    None = 0,
    Fast = 1,
    Strong = 2,
    ToughSkin = 4,
}

/// <summary>An animal of the test zoo.</summary>
[WeftClass(Creatable = true)]
public partial class Animal : EngineObject
{
    /// <summary>How many were destroyed on this thread: other tests, which run beside, destroy theirs on their own.</summary>
    [ThreadStatic]
    public static int DestroyedCount;

    /// <summary>What it is called.</summary>
    [Property]
    public string Name { get; set; } = "animal";

    [Property]
    public float Speed { get; set; } = 1;

    [Property]
    public int Legs { get; set; } = 4;

    [Property]
    public Vector3 Position { get; set; }

    [Property]
    public Mood Mood { get; set; }

    [Property]
    public Traits Traits { get; set; }

    [Property]
    public Animal? Friend { get; set; }

    [Property]
    public string[] Tags { get; set; } = [];

    [Property]
    public int Id { get; } = 7;

    [Signal]
    public Signal<int, string> Hurt { get; } = new();

    [Signal]
    public Signal Died { get; } = new();

    [Method]
    public string Speak(string word = "...") => $"{Name}: {word}";

    [Method]
    public string Command(string word, int times = 2, bool loud = false, Mood mood = Mood.Angry, string? then = null) => $"{word} {times} {loud} {mood} {then ?? "stop"}";

    [Method]
    public (int, string) Pair() => (1, "one");

    [Method]
    public Vector3 Move(Vector3 by)
    {
        Position += by;
        return Position;
    }

    [Method]
    public int Sum(int[] numbers) => numbers.Sum();

    [Method]
    public string Describe(Mood mood, Traits traits) => $"{mood}/{traits}";

    [Method]
    public static Animal Make(string name) => new() { Name = name };

    [Method]
    public void Wound(int amount) => Hurt.Emit(amount, Name);

    [Method]
    public void Kill() => Died.Emit();

    [Method]
    public void Keep() => Adopt();

    [Method]
    public void Call(ScriptFunction callback) => callback.Call([Value.Int(5), Value.String("five")], []);

    [Method]
    public double Apply(ScriptFunction callback)
    {
        var result = new Value[1];
        callback.Call([Value.Float(2)], result);
        return result[0].ToDouble();
    }

    protected override void OnDestroyed() => DestroyedCount++;
}

[WeftClass]
public partial class Dog : Animal
{
    [Property]
    public bool Barks { get; set; } = true;
}

[WeftClass(ModsBlocked = true, Creatable = true)]
public partial class Secret : EngineObject
{
    [Method]
    public static int Known() => 7;

    [Method]
    public string Reveal() => "hidden";
}

/// <summary>Says which script is asking, wherever a script can get into a class.</summary>
[WeftClass(Creatable = true)]
public partial class Doorman : EngineObject
{
    private string _set = "";

    [Property]
    public string MadeFor { get; } = Asking();

    [Property]
    public string Guest
    {
        get => _set + " " + Asking();
        set => _set = value + Asking();
    }

    [Method]
    public static string Asking() => (ScriptCaller.Current as ScriptOwner)?.Id ?? "nobody";
}

[WeftClass(Scriptable = false)]
public partial class Internal : EngineObject
{
    [Method]
    public static Internal Create() => new();
}

[WeftClass]
public partial class Holder : EngineObject
{
    [Property]
    public Internal? Hidden { get; set; }

    [Property]
    public Secret? Secret { get; set; }
}

[ScriptLibrary("zoo")]
public static partial class ZooLibrary
{
    public static List<Animal> Residents { get; } = [];

    [Method]
    public static int Count() => Residents.Count;

    [Method]
    public static Animal? Find(string name) => Residents.Find(a => a.Name == name);

    [Method]
    public static int Groom(Traits? traits) => traits is { } given ? (int)given : -1;
}

/// <summary>An object with one property of each kind a tween can animate, and some it cannot.</summary>
[WeftClass]
public partial class Mover : EngineObject
{
    private int _limited;

    [Property]
    public float Speed { get; set; }

    [Property]
    public int Count { get; set; }

    [Property]
    public Vector3 Tint { get; set; }

    [Property]
    public Quaternion Turn { get; set; } = Quaternion.Identity;

    [Property]
    public string Label { get; set; } = "";

    [Property]
    public float Locked { get; } = 1;

    /// <summary>A property whose setter refuses values above 5.</summary>
    [Property]
    public int Limited
    {
        get => _limited;
        set => _limited = value > 5 ? throw new ValueException("too big") : value;
    }
}
