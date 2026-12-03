using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace MissionGunner
{
    /// <summary>
    /// Feature 7: Long Live The Brotherhood.
    ///
    /// The player no longer drops into the map alone. Their spawn is held until enough friendly bots
    /// exist to fill a four-man fire team, the player is spawned with that team, and every member is
    /// given one of four roles. The player's accepted loadout chooses their role, so picking a rifle,
    /// a grenade launcher, a support weapon or the squad leader kit is how you choose what you play.
    ///
    /// The squad is a normal <see cref="Squad"/>, not a parallel system: the bots are moved into the
    /// player's squad with <c>AiActorController.ChangeToSquad</c>, so the game's own order, formation,
    /// cover and vehicle logic applies. Only the first four members are allowed in - a
    /// <see cref="Squad.AddMember"/> prefix refuses a fifth.
    ///
    /// The second half is the squad radio. AI members report contacts in the chat box using the
    /// compass bearing from feature 6, the distance, and what they can see - but only what the squad
    /// does not know yet: see Lltb.Threats.cs. The player does not generate callouts - only the AI
    /// squadmates do.
    /// </summary>
    internal static partial class Lltb
    {
        internal static ConfigEntry<bool> Enabled;

        /// <summary>Enabled, and the "Long Live The Brotherhood" box on "AHEADS: The Brotherhood" is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Brotherhood); }
        }

        internal static ConfigEntry<int> SquadSize;

        // The same size, on the mutator, where it is worth changing from match to match. The config
        // entry above is the master; the mutator setting wins when it has been set.
        internal const string SquadSizeId = "fireTeamSize";
        internal const float DefaultSquadSize = 4f;
        internal const int MinSquadSize = 2;
        internal const int MaxSquadSize = 8;

        /// <summary>
        /// How many actors the fire team holds, the player included. Read through here rather than
        /// off the config entry so the mutator's slider is honoured too.
        /// </summary>
        internal static int SquadSizeValue
        {
            get
            {
                int fromMutator = Mathf.RoundToInt(
                    Mutators.Range(Mutators.Feature.Brotherhood, SquadSizeId, DefaultSquadSize));

                int size = fromMutator >= MinSquadSize ? fromMutator : SquadSize.Value;
                return Mathf.Clamp(size, MinSquadSize, MaxSquadSize);
            }
        }
        internal static ConfigEntry<float> MaxWait;
        internal static ConfigEntry<float> RadioGap;
        internal static ConfigEntry<float> CalloutRange;
        internal static ConfigEntry<float> ChatDuration;
        internal static ConfigEntry<float> RallySeconds;
        internal static ConfigEntry<bool> Diagnostic;

        internal enum SquadRole
        {
            TeamLeader,
            Grenadier,
            AutomaticRifleman,
            Assault,
            Rifleman
        }

        /// <summary>One chat line, drawn the way Ravenfield draws bot chat: "Name: message".</summary>
        private sealed class ChatLine
        {
            internal string Speaker;
            internal Color SpeakerColor;
            internal string Message;
            internal float Time;
        }

        private const int MaxChatLines = 10;
        private const int VisibleChatLines = 7;

        // Layout is shared by the radio and the squad bar so the two always line up.
        private const float ChatWidth = 720f;
        private const float ChatBottomMargin = 120f;
        private const float ChatLineHeight = 21f;
        private const float ChatFontSize = 17f;
        private const float ChatFadeSeconds = 1f;
        private const float SquadBarHeight = 22f;
        private const float SquadBarGap = 6f;

        private static readonly Dictionary<int, SquadRole> Roles = new Dictionary<int, SquadRole>();
        private static readonly Dictionary<string, float> LastCallout = new Dictionary<string, float>();
        private static readonly List<ChatLine> Lines = new List<ChatLine>();

        /// <summary>
        /// Actor indices of the bots that make up the player's fire team. It survives the player's
        /// death: a member drops out of the <see cref="Squad"/> when it dies, but its index stays
        /// here so the same bot rejoins when it respawns.
        /// </summary>
        private static readonly List<int> Roster = new List<int>();

        private static SquadRole _playerRole = SquadRole.Rifleman;

        /// <summary>
        /// The player is leading the fire team because the AI team leader was killed and the squad
        /// elected them. Their kit role no longer describes what they are doing, so the squad is laid
        /// out as if they had the leader's slot. Cleared on their next death: a new life forms a new
        /// team, and command goes with the leader's kit again.
        /// </summary>
        private static bool _playerInCommand;

        private static bool _active;
        private static bool _announced;
        private static bool _deployPending;
        private static bool _deployTimedOut;

        /// <summary>
        /// The squad wait stalled - the waves could not deliver the fire team - so the player
        /// deployed anyway and the team is drafted from living bots wherever they are.
        /// </summary>
        private static bool _deployDraft;
        private static float _deployProgressAt;
        private static int _deployProgressKey;
        private static bool _playerWasDead;
        private static float _deployStarted;
        private static int _deployHave;
        private static int _deployNeed;
        private static Coroutine _deployRoutine;
        private static Coroutine _rallyRoutine;
        private static float _rallyDeadline;
        private static readonly List<AiActorController> RallyHeld = new List<AiActorController>();
        private static string _formationKey;
        private static string _lastOrderKey;

        // One spawn transform per life, shared by the player and the whole fire team.
        private const float SquadSpawnRadius = 40f;

        private static Vector3 _squadSpawnPosition;
        private static SpawnPoint _squadSpawnPoint;
        private static int _squadSpawnCount;
        private static int _squadSpawnGeneration;
        private static int _spawnGeneration;
        private static bool _placeOnSpawn;

        // The game re-plans squad orders often; see OnSquadOrder.
        private const float OrderGap = 30f;
        private static float _lastOrderSpoken = -999f;

        private static float _nextTick;
        private static float _nextFormAttempt;

        private static GUIStyle _deployStyle;
        private static GUIStyle _statusStyle;
        private static GUIStyle _chatStyle;
        private static float _styleScale = -1f;

        internal static void Reset()
        {
            if (_deployRoutine != null && MissionGunnerPlugin.Instance != null)
            {
                MissionGunnerPlugin.Instance.StopCoroutine(_deployRoutine);
            }

            ReleaseRally();
            _rallyDeadline = 0f;

            _deployRoutine = null;
            _deployPending = false;
            _deployTimedOut = false;
            _deployDraft = false;
            _deployProgressAt = 0f;
            _deployProgressKey = 0;
            _deployHave = 0;
            _deployNeed = 0;
            _announced = false;
            _active = false;
            _playerWasDead = false;
            _playerRole = SquadRole.Rifleman;
            _playerInCommand = false;
            _formationKey = null;
            _lastOrderKey = null;
            _lastOrderSpoken = -999f;
            ResetThreats();
            CalloutContext.Reset();
            ResetVehicles();
            ResetCommands();
            ResetStatus();
            _nextTick = 0f;

            // A new level starts a new deployment generation.
            _spawnGeneration = 0;
            _squadSpawnGeneration = 0;
            _squadSpawnPoint = null;
            _squadSpawnPosition = Vector3.zero;
            _squadSpawnCount = 0;
            _placeOnSpawn = false;
            _nextFormAttempt = 0f;

            Roles.Clear();
            LastCallout.Clear();
            Lines.Clear();
            Roster.Clear();
            ResetVoice();
        }

        /// <summary>
        /// The role the fire team gave this member, for the visor's squad labels: a man is known
        /// by what he carries, not by the codename the game generated for his body. Null when the
        /// actor is not one of ours (another squad's bot, or a life before this one).
        /// </summary>
        internal static SquadRole? RoleOf(Actor actor)
        {
            SquadRole role;
            return actor != null && Roles.TryGetValue(actor.actorIndex, out role)
                ? (SquadRole?)role
                : null;
        }

        /// <summary>
        /// What the visor calls a fire team member: his role, with the leader named for what he
        /// is. Role names are the words the radio already uses, so one man sounds like one man.
        /// </summary>
        internal static string RoleLabel(Actor actor)
        {
            var role = RoleOf(actor);
            if (role == null)
            {
                return null;
            }

            switch (role.Value)
            {
                case SquadRole.TeamLeader: return "TL";
                case SquadRole.Grenadier: return "Gren";
                case SquadRole.AutomaticRifleman: return "AR";
                case SquadRole.Assault: return "Aslt";
                case SquadRole.Rifleman: return "Rfm";
                default: return null;
            }
        }
    }
}
