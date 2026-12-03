// Standalone policy tests: compile the production CalloutContext.cs against these small game doubles.
using System;
using System.Collections.Generic;
using MissionGunner;
using UnityEngine;

namespace UnityEngine
{
    public class Component
    {
        public Vehicle Parent;
        public T GetComponentInParent<T>() where T : class { return Parent as T; }
    }
    public static class Time { public static float time; }
    public static class Mathf
    {
        public static float Max(float a, float b) { return Math.Max(a, b); }
        public static float Clamp01(float f) { return Math.Max(0, Math.Min(1, f)); }
    }
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public float sqrMagnitude { get { return x * x + y * y + z * z; } }
        public static Vector3 operator +(Vector3 a, Vector3 b) { return new Vector3(a.x + b.x, a.y + b.y, a.z + b.z); }
        public static Vector3 operator -(Vector3 a, Vector3 b) { return new Vector3(a.x - b.x, a.y - b.y, a.z - b.z); }
        public static Vector3 operator *(Vector3 a, float f) { return new Vector3(a.x * f, a.y * f, a.z * f); }
        public static float Dot(Vector3 a, Vector3 b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
    }
}
public class Vehicle { public bool Air; public bool IsAircraft() { return Air; } }
public class Seat { public Vehicle vehicle; }
public class Actor
{
    public bool dead; public int team; public Seat seat; public Vector3 position;
    public bool IsSeated() { return seat != null; }
    public Vector3 Position() { return position; }
    public Vector3 CenterPosition() { return position; }
}
public class Squad
{
    public List<AiActorController> aiMembers = new List<AiActorController>();
    public bool Engage = true;
    public bool MayEngageTarget(Actor target) { return Engage; }
}
public class AiActorController
{
    public Actor actor; public Squad squad; public Actor target; public bool TakingFire;
    public bool IsTakingFire() { return TakingFire; }
    public bool HasSpottedTarget() { return target != null; }
    public Actor GetTarget() { return target; }
}
public class Weapon : Component { }
public class Projectile { public Actor killCredit; public Weapon sourceWeapon; }
public class DamageInfo { public Actor sourceActor; public Weapon sourceWeapon; public float healthDamage, balanceDamage; }
public class ExplosionConfiguration { public float damage, balanceDamage, damageRange, balanceRange; }
public class ExplosionInfo { public Actor sourceActor; public Weapon sourceWeapon; public ExplosionConfiguration configuration; public Vector3 point; }
public class Fps { public Squad playerSquad; }
public static class LocalPlayer { public static Actor actor; public static Fps controller; }
namespace MissionGunner
{
    internal static class Lltb
    {
        internal static bool On = true;
        internal static Setting CalloutRange = new Setting();
        internal class Setting { public float Value = 300f; }
    }
}

internal static class CalloutContextTests
{
    private static int passed;
    private static void Check(bool result, string name)
    {
        if (!result) { throw new Exception("FAIL: " + name); }
        passed++;
        Console.WriteLine("PASS: " + name);
    }
    private static void Main()
    {
        var player = new Actor { team = 0 };
        var squad = new Squad();
        var observer = new AiActorController { actor = player, squad = squad };
        squad.aiMembers.Add(observer);
        LocalPlayer.actor = player;
        LocalPlayer.controller = new Fps { playerSquad = squad };
        var aircraft = new Vehicle { Air = true };
        var enemy = new Actor { team = 1, seat = new Seat { vehicle = aircraft }, position = new Vector3(0, 200, 30) };
        observer.target = enemy;
        Check(!CalloutContext.Relevant(observer, enemy), "harmless flyover is silent");
        Check(!CalloutContext.HasRelevantContact(squad), "flyover is not a firefight");
        var bomb = new ExplosionInfo { sourceActor = enemy, point = new Vector3(20, 0, 0),
            configuration = new ExplosionConfiguration { damage = 100, damageRange = 20 } };
        CalloutContext.OnExplosion(bomb);
        Check(CalloutContext.Relevant(observer, enemy), "nearby bombing makes aircraft relevant");
        Check(!CalloutContext.HasGroundCombatContact(squad), "air attack never starts ground assault");
        player.position = new Vector3(1000, 0, 0);
        Check(!CalloutContext.Relevant(observer, enemy), "bombing elsewhere is not local danger");
        player.position = new Vector3();
        Time.time = 31;
        Check(!CalloutContext.Relevant(observer, enemy), "attack evidence expires");
        CalloutContext.Reset();
        bomb.configuration.damage = 0;
        CalloutContext.OnExplosion(bomb);
        Check(!CalloutContext.Relevant(observer, enemy), "smoke is not bombing evidence");
        CalloutContext.OnDamage(player, new DamageInfo { sourceActor = enemy, healthDamage = 10 });
        Check(CalloutContext.Relevant(observer, enemy), "actual air damage establishes danger");
        CalloutContext.Reset();
        CalloutContext.OnProjectileMoved(new Projectile { killCredit = enemy }, new Vector3(-20, 5, 0), new Vector3(20, 5, 0));
        Check(CalloutContext.Relevant(observer, enemy), "strafing near miss establishes danger");
        CalloutContext.Reset();
        CalloutContext.OnProjectileMoved(new Projectile { killCredit = enemy }, new Vector3(-20, 50, 0), new Vector3(20, 50, 0));
        Check(!CalloutContext.Relevant(observer, enemy), "rounds high overhead are irrelevant");
        CalloutContext.OnDamage(player, new DamageInfo { sourceActor = enemy });
        Check(!CalloutContext.Relevant(observer, enemy), "zero damage is not attack evidence");
        var wingman = new Actor { team = 0, seat = new Seat { vehicle = new Vehicle { Air = true } } };
        CalloutContext.OnProjectileMoved(new Projectile { killCredit = wingman }, new Vector3(-20, 0, 0), new Vector3(20, 0, 0));
        Check(!CalloutContext.Relevant(observer, wingman), "friendly aircraft is never a hostile warning");
        var squadmate = new Actor { team = 0, position = new Vector3(100, 0, 0) };
        squad.aiMembers.Add(new AiActorController { actor = squadmate, squad = squad });
        CalloutContext.OnProjectileMoved(new Projectile { killCredit = enemy }, new Vector3(80, 5, 0), new Vector3(120, 5, 0));
        Check(CalloutContext.Relevant(observer, enemy), "squadmate near miss establishes local danger");
        CalloutContext.Reset();
        bomb.sourceWeapon = new Weapon { Parent = aircraft };
        bomb.configuration.damage = 100;
        enemy.seat = null;
        CalloutContext.OnExplosion(bomb);
        enemy.seat = new Seat { vehicle = aircraft };
        Check(CalloutContext.Relevant(observer, enemy), "mounted bomb weapon retains aircraft attribution after pilot exits");
        CalloutContext.Reset();
        Check(!CalloutContext.Relevant(observer, enemy), "scene reset clears attack evidence");
        var infantry = new Actor { team = 1, position = new Vector3(100, 0, 0) };
        Check(CalloutContext.Relevant(observer, infantry), "local infantry stays reportable");
        var tank = new Actor { team = 1, seat = new Seat { vehicle = new Vehicle() }, position = new Vector3(1000, 0, 0) };
        Check(!CalloutContext.Relevant(observer, tank), "distant ground vehicle obeys range");
        observer.target = infantry;
        squad.Engage = false;
        Check(CalloutContext.ObservingOnly(observer, infantry), "hold fire uses observation language");
        Check(!CalloutContext.HasGroundCombatContact(squad), "stealth sighting does not trigger assault");
        squad.Engage = true;
        Check(CalloutContext.HasGroundCombatContact(squad), "engageable infantry permits ground drill");
        player.seat = new Seat { vehicle = new Vehicle { Air = true } };
        Check(CalloutContext.Relevant(observer, enemy), "airborne observer still reports aircraft");
        player.seat = null;
        Check(!CalloutContext.Relevant(observer, new Actor { team = 0 }), "friendly contact is ignored");
        Check(!CalloutContext.Relevant(observer, new Actor { team = 1, dead = true }), "dead contact is ignored");
        Console.WriteLine(passed + " tests passed.");
    }
}
