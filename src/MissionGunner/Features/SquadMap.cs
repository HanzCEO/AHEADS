using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace MissionGunner
{
    /// <summary>
    /// The platoon map: the game's own expanding minimap, with the squads named on it.
    ///
    /// Ravenfield's map draws every friendly soldier as a dot and nothing else - a squad is six
    /// dots you cannot tell from any other six, and the only unit the map ever names is your
    /// own. A platoon fights by squads, and a player giving orders from the map is guessing which
    /// dots are which.
    ///
    /// While the map key is held (the game expands its minimap), each friendly squad is named at
    /// its leader's position with its callsign in NATO short form: Alpha-One is "A1", Bravo-One
    /// is "B1", Charlie-Two is "C2". The letter is the squad's place in its platoon, the number
    /// is the platoon - the same callsigns the radio uses (feature 10), so the map, the platoon
    /// net and the visor all call one squad one name. Your own squad has a bolder label with a
    /// team-colour underline and keeps its name even when the player leads it.
    ///
    /// Each label is placed through the map's own rectangle - the game's map is a RawImage on the
    /// HUD canvas, and the picture it shows does not always fill the screen edge to edge - and
    /// every callsign sits on a dark plate with a team-colour accent, so one glance picks a squad out
    /// of any terrain. The squad's own order is marked too: where its leader is taking it is
    /// drawn as a gold diamond with the order in words under it (<see cref="SquadObjective"/>),
    /// which the compass also points at.
    ///
    /// IMGUI places the labels above the map picture. HudLayers gives the commander order popup
    /// and native menus priority, and the visor uses the same projection for recent contacts.
    /// </summary>
    internal static class SquadMap
    {
        internal static Mutators.Setting<bool> Enabled;

        /// <summary>Enabled, and the "Platoon Coordination" box on The Brotherhood mutator is ticked.</summary>
        internal static bool On
        {
            get { return Enabled.Value && Mutators.Active(Mutators.Feature.Platoon); }
        }

        /// <summary>How open the map has to be before the labels appear, 0 to 1.</summary>
        private const float OpenEnough = 0.9f;

        private static readonly Color Gold = new Color(1f, 0.82f, 0.25f, 1f);
        private static readonly Color Ink = new Color(0.04f, 0.08f, 0.11f, 0.94f);
        private static readonly Color Paper = new Color(0.92f, 0.96f, 1f);

        private static GUIStyle _style;
        private static GUIStyle _ownStyle;
        private static GUIStyle _objectiveStyle;
        private static float _styleScale = -1f;
        private static readonly System.Reflection.FieldInfo MapOpenness = AccessTools.Field(typeof(MinimapUi), "minimapOpenness");
        private static MinimapUi _mapCanvasOwner;
        private static Canvas _mapCanvas;
        private static System.Reflection.FieldInfo _waypoint = AccessTools.Field(typeof(AiActorController), "waypoint");
        private static readonly Dictionary<Squad, Vector3> Annotations = new Dictionary<Squad, Vector3>();
        private static Button _supportButton;
        private static Button _holdButton;
        private static StrategyUi _orderMap;
        private static Vector3 _orderPoint;

        /// <summary>
        /// <c>MinimapUi.minimapOpenness</c>, 0 to 1: how far through its slide the map is. The
        /// labels are placed from the map camera's fixed projection, so during the slide they
        /// would sit over the wrong part of the screen; they wait for the map to be fully open.
        /// </summary>
        private static bool MapAtLeast(float openness)
        {
            return MapOpenness != null && (float)MapOpenness.GetValue(MinimapUi.instance) >= openness;
        }

        private static bool HasMapImage
        {
            get
            {
                var image = MinimapUi.instance != null ? MinimapUi.instance.minimap : null;
                return image != null && image.isActiveAndEnabled;
            }
        }

        internal static bool ExpandedMapVisible
        {
            get
            {
                if (!HasMapImage) { return false; }
                if (SteelInput.GetButton(SteelInput.KeyBinds.Map)) { return true; }
                var map = MinimapUi.instance;
                if (_mapCanvasOwner != map)
                {
                    _mapCanvasOwner = map;
                    _mapCanvas = map.GetComponent<Canvas>();
                }
                return _mapCanvas != null && _mapCanvas.isActiveAndEnabled;
            }
        }

        internal static bool MapOpen
        {
            get
            {
                return HasMapImage && (CommanderMapOpen || (SteelInput.GetButton(SteelInput.KeyBinds.Map) &&
                    (MapOpenness == null || MapAtLeast(OpenEnough))));
            }
        }

        internal static bool CommanderMapOpen
        {
            get { return StrategyUi.instance != null && StrategyUi.IsOpen(); }
        }

        internal static void ShowPositionOrders(StrategyUi ui, Vector3 point)
        {
            var move = ui.dropdownButtons != null && ui.dropdownButtons.Length > 0 ? ui.dropdownButtons[0] : null;
            if (move == null) { return; }
            bool showSupport = Lltb.CanAssignMapSupport();
            bool showHold = Lltb.CanOrderPosition();
            if (_orderMap != ui || _holdButton == null || _supportButton == null)
            {
                if (!showSupport && !showHold) { return; }
                _orderMap = ui;
                _holdButton = AddMapOrder(move, ui, "Hold Position", Lltb.AssignMapPosition);
                _supportButton = AddMapOrder(move, ui, "Support Position", Lltb.AssignMapSupport);
            }
            _holdButton.gameObject.SetActive(showHold);
            _supportButton.gameObject.SetActive(showSupport);
            if (!showHold && !showSupport) { return; }

            _orderPoint = point;
            Vector3 holdPoint = point;
            _holdButton.interactable = showHold && Lltb.SnapPositionOrder(ref holdPoint);
            _supportButton.interactable = showSupport && Tactics.SnapToNavmesh(ref point);

            var moveRect = (RectTransform)move.transform;
            if (moveRect.parent.GetComponent<LayoutGroup>() == null)
            {
                var holdRect = (RectTransform)_holdButton.transform;
                var supportRect = (RectTransform)_supportButton.transform;
                float width = Mathf.Max(128f, moveRect.rect.width);
                holdRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, width);
                supportRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, width);
                float offset = (moveRect.rect.width + width) * 0.5f + 4f;
                Vector3 center = moveRect.TransformPoint(moveRect.rect.center);
                float rightEdge = center.x + (offset + width * 0.5f) * moveRect.lossyScale.x;
                Vector2 position = moveRect.anchoredPosition + Vector2.right * (rightEdge < Screen.width ? offset : -offset);
                float row = moveRect.rect.height + 4f;
                bool fitsBelow = center.y > (row + moveRect.rect.height * 0.5f) * moveRect.lossyScale.y;
                holdRect.anchoredPosition = position;
                supportRect.anchoredPosition = position + Vector2.up * (showHold ? (fitsBelow ? -row : row) : 0f);
            }
        }

        private static Button AddMapOrder(Button template, StrategyUi map, string title, System.Func<Vector3, bool> assign)
        {
            var button = Object.Instantiate(template, template.transform.parent, false);
            button.name = "MissionGunner." + title;
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(delegate
            {
                if (!assign(_orderPoint)) { return; }
                SquadPointUi.PlayCommitOrderQuick();
                map.ClearPoint();
            });
            var label = button.GetComponentInChildren<Text>(true);
            if (label != null) { label.text = title; }
            return button;
        }

        internal static void Reset()
        {
            Annotations.Clear();
            _mapCanvasOwner = null;
            _mapCanvas = null;
            _style = null;
            _ownStyle = null;
            _objectiveStyle = null;
            _styleScale = -1f;
        }

        internal static void DrawGuidance()
        {
            if ((!On && !Lltb.On) || !MapOpen || MinimapCamera.instance == null) { return; }
            var player = LocalPlayer.actor;
            var squad = LocalPlayer.squad;
            if (player == null || player.dead || squad == null) { return; }
            Rect map = MapRect();
            var evt = Event.current;
            if (!CommanderMapOpen && evt.type == EventType.MouseDown && evt.button == 1 && evt.shift &&
                squad.HasPlayerLeader() && map.Contains(evt.mousePosition))
            {
                float x = (evt.mousePosition.x - map.x) / map.width;
                float y = 1f - (evt.mousePosition.y - map.y) / map.height;
                Ray ray = MinimapCamera.instance.camera.ViewportPointToRay(new Vector3(x, y, 0f));
                RaycastHit hit;
                if (Physics.Raycast(ray, out hit, 5000f, 1))
                {
                    Annotations[squad] = hit.point;
                    evt.Use();
                }
            }
            if (evt.type != EventType.Repaint) { return; }
            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            if (_style == null || !HudStyle.IsCurrent(_style))
            {
                _style = HudStyle.Label(15f * scale, TextAnchor.MiddleCenter);
                _style.clipping = TextClipping.Clip;
            }
            if (squad.HasPlayerLeader() && !CommanderMapOpen)
            {
                HudStyle.Text(new Rect(map.x + 10f * scale, map.y + 8f * scale, 280f * scale, 20f * scale),
                    "Shift + right click: squad marker", _style, Color.white, 1f);
            }

            var leader = squad.Leader() as AiActorController;
            if (leader != null && leader.actor != null && !leader.actor.dead &&
                leader.HasPath() && leader.vectorPath != null && _waypoint != null)
            {
                int start = Mathf.Clamp((int)_waypoint.GetValue(leader), 0, leader.vectorPath.Count);
                Vector3 previous = leader.actor.Position();
                for (int i = start; i < leader.vectorPath.Count && i < start + 32; i++)
                {
                    DrawRouteSegment(map, previous, leader.vectorPath[i], scale);
                    previous = leader.vectorPath[i];
                }
            }

            Vector3 marker;
            if (Annotations.TryGetValue(squad, out marker)) { DrawMapNote(map, marker, "SQUAD", Gold, scale); }
            if (Lltb.TryGetSupportPosition(squad, out marker)) { DrawMapNote(map, marker, "SUPPORT POSITION", Gold, scale); }
            string positionLabel;
            if (!On && Lltb.TryGetPositionOrder(squad, out marker, out positionLabel))
            {
                DrawMapNote(map, marker, positionLabel, Gold, scale);
            }
            if (!squad.HasPlayerLeader()) { return; }
            var squads = ActorManager.GetSquadsOnTeam(player.team);
            if (squads == null) { return; }
            foreach (var other in squads)
            {
                if (other == null || other == squad || other.disbanded) { continue; }
                Vector3 objective;
                string label;
                if (SquadObjective.TryGet(other, out objective, out label))
                {
                    DrawMapNote(map, objective, Callsigns.Short(other) + " " + label,
                        HudStyle.TeamColor(player.team), scale);
                }
                if (other.aiMembers != null)
                {
                    foreach (var observer in other.aiMembers)
                    {
                        var target = observer != null ? observer.GetTarget() : null;
                        if (!SquadPerception.Sees(observer, target)) { continue; }
                        DrawMapNote(map, target.CenterPosition(), Callsigns.Short(other) + " CONTACT",
                            HudStyle.TeamColor(target.team), scale);
                        break;
                    }
                }
                if (Annotations.TryGetValue(other, out marker))
                {
                    DrawMapNote(map, marker, Callsigns.Short(other), Gold, scale);
                }
            }
        }

        private static bool MapPoint(Rect map, Vector3 world, out Vector2 point)
        {
            Vector3 view = MinimapCamera.WorldToNormalizedPosition(world);
            point = new Vector2(map.x + view.x * map.width, map.y + (1f - view.y) * map.height);
            return view.z > 0f && view.x >= 0f && view.x <= 1f && view.y >= 0f && view.y <= 1f;
        }

        private static void DrawRouteSegment(Rect map, Vector3 from, Vector3 to, float scale)
        {
            Vector2 a, b;
            if (!MapPoint(map, from, out a) || !MapPoint(map, to, out b)) { return; }
            Vector2 delta = b - a;
            float length = delta.magnitude;
            if (length < 1f) { return; }
            Matrix4x4 original = GUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg, a);
                HudStyle.Bar(new Rect(a.x, a.y - scale, length, 2f * scale), Gold, 0f);
            }
            finally { GUI.matrix = original; }
        }

        private static void DrawMapNote(Rect map, Vector3 world, string label, Color color, float scale)
        {
            Vector2 point;
            if (!MapPoint(map, world, out point)) { return; }
            Rect bounds = Rect.MinMaxRect(Mathf.Max(0f, map.xMin) + 4f * scale, Mathf.Max(0f, map.yMin) + 4f * scale,
                Mathf.Min(Screen.width, map.xMax) - 4f * scale, Mathf.Min(Screen.height, map.yMax) - 4f * scale);
            if (!bounds.Contains(point)) { return; }
            HudStyle.Bar(new Rect(point.x - 3f * scale, point.y - 3f * scale, 6f * scale, 6f * scale), color, 1f);
            var note = Fit(new Rect(point.x + 5f * scale, point.y - 9f * scale, 150f * scale, 18f * scale), bounds);
            HudStyle.Text(note, label, _style, color, 1f);
        }

        /// <summary>
        /// The map's rectangle in IMGUI pixels. The expanded map is a RawImage on the HUD canvas,
        /// not the screen itself: the canvas can be scaled, the map can be pinned to another
        /// parent (the loadout screen does that), and its picture does not have to fill the
        /// screen edge to edge. A world position only lands on the right patch of map through
        /// the image's own rect, which is the same space the game anchors its spawn point buttons
        /// to. Falls back to the full screen when there is no rect to read.
        /// </summary>
        private static Rect MapRect()
        {
            var image = MinimapUi.instance != null ? MinimapUi.instance.minimap : null;
            var rect = image != null ? image.rectTransform : null;
            if (rect == null)
            {
                return new Rect(0f, 0f, Screen.width, Screen.height);
            }

            Rect local = rect.rect;
            var scale = rect.lossyScale;
            var pivot = rect.position;

            // The canvas is screen-space, so the transform is already in screen pixels with y
            // running up from the bottom of the screen; the rect is the image around its pivot.
            float left = pivot.x + local.x * scale.x;
            float bottom = pivot.y + local.y * scale.y;
            float width = local.width * scale.x;
            float height = local.height * scale.y;

            if (width < 1f || height < 1f)
            {
                return new Rect(0f, 0f, Screen.width, Screen.height);
            }

            // IMGUI measures y down from the top of the screen.
            return new Rect(left, Screen.height - (bottom + height), width, height);
        }

        internal static void DrawContacts()
        {
            if (Event.current.type != EventType.Repaint || !Visor.On || MinimapCamera.instance == null || !MapOpen)
            {
                return;
            }

            var player = LocalPlayer.actor;
            if (player == null || player.dead || player.team < 0 || player.team > 1) { return; }

            Rect map = MapRect();
            float size = 8f * Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            Rect bounds = Rect.MinMaxRect(Mathf.Max(0f, map.xMin) + size, Mathf.Max(0f, map.yMin) + size,
                Mathf.Min(Screen.width, map.xMax) - size, Mathf.Min(Screen.height, map.yMax) - size);
            float now = Time.time;
            foreach (var contact in SquadPerception.Contacts(player.team))
            {
                if (!contact.FreshFor(player.team, now)) { continue; }
                Vector3 view = MinimapCamera.WorldToNormalizedPosition(contact.Position);
                if (view.z <= 0f) { continue; }
                var at = new Vector2(map.x + view.x * map.width, map.y + (1f - view.y) * map.height);
                if (!bounds.Contains(at)) { continue; }

                Color color = HudStyle.TeamColor(contact.Target.team);
                color.a = 1f - (now - contact.Seen) / SquadPerception.ContactSeconds;
                Matrix4x4 matrix = GUI.matrix;
                try
                {
                    GUIUtility.RotateAroundPivot(45f, at);
                    HudStyle.Bar(new Rect(at.x - size / 2f, at.y - size / 2f, size, size), color, 1f);
                }
                finally { GUI.matrix = matrix; }
            }
        }

        /// <summary>Draws squad and objective labels above routes and contacts.</summary>
        internal static void Draw()
        {
            if (Event.current.type != EventType.Repaint || !On ||
                MinimapUi.instance == null || MinimapCamera.instance == null)
            {
                return;
            }

            // Only while the map is really up: the game slides its own minimap open over a fifth
            // of a second, and a label flashing up during the slide reads as a glitch.
            if (!MapOpen)
            {
                return;
            }

            var player = LocalPlayer.actor;
            var fps = LocalPlayer.controller;
            if (player == null || player.dead || fps == null)
            {
                return;
            }

            float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 2f);
            if (_styleScale != scale || !HudStyle.IsCurrent(_style) || !HudStyle.IsCurrent(_ownStyle) ||
                !HudStyle.IsCurrent(_objectiveStyle))
            {
                _styleScale = scale;
                _style = HudStyle.Label(15f * scale, TextAnchor.MiddleCenter);
                _style.clipping = TextClipping.Clip;
                _ownStyle = HudStyle.Label(16f * scale, TextAnchor.MiddleCenter);
                _ownStyle.fontStyle = FontStyle.Bold;
                _objectiveStyle = HudStyle.Label(15f * scale, TextAnchor.MiddleCenter);
                _objectiveStyle.fontStyle = FontStyle.Bold;
                _objectiveStyle.clipping = TextClipping.Clip;
            }

            Rect map = MapRect();
            Rect bounds = Rect.MinMaxRect(Mathf.Max(0f, map.xMin), Mathf.Max(0f, map.yMin),
                Mathf.Min(Screen.width, map.xMax), Mathf.Min(Screen.height, map.yMax));
            if (bounds.width < 24f * scale || bounds.height < 24f * scale)
            {
                return;
            }

            var squads = ActorManager.GetSquadsOnTeam(player.team);
            if (squads == null)
            {
                return;
            }

            Color team = HudStyle.TeamColor(player.team);
            team.a = 1f;
            List<Label> labels = new List<Label>(squads.Count);
            for (int i = 0; i < squads.Count; i++)
            {
                var squad = squads[i];
                var leader = squad != null && !squad.disbanded ? squad.Leader() : null;
                var actor = leader != null ? leader.actor : null;
                if (actor == null || actor.dead)
                {
                    continue;
                }

                // The same projection the game's own map blits use; off-map squads (in a vehicle
                // beyond the frame, in transit) simply do not get a label this frame.
                Vector3 view = MinimapCamera.WorldToNormalizedPosition(actor.Position());
                if (view.z <= 0f || view.x < 0.02f || view.x > 0.98f || view.y < 0.02f || view.y > 0.98f)
                {
                    continue;
                }

                var anchor = new Vector2(map.x + view.x * map.width, map.y + (1f - view.y) * map.height);
                if (!bounds.Contains(anchor))
                {
                    continue;
                }

                var label = new Label { Code = Callsigns.Short(squad), Anchor = anchor, Own = squad == fps.playerSquad };
                if (label.Own)
                {
                    labels.Insert(0, label);
                }
                else
                {
                    labels.Add(label);
                }
            }

            Rect objectiveLabel = default(Rect);
            Vector2 destination = Vector2.zero;
            Vector3 objective;
            string order;
            if (SquadObjective.TryGet(out objective, out order))
            {
                Vector3 view = MinimapCamera.WorldToNormalizedPosition(objective);
                if (view.z > 0f)
                {
                    // Off-map objectives are held at the edge, the way the game clamps its own
                    // blits: the marker keeps saying which way out of the frame to go.
                    float ox = map.x + Mathf.Clamp(view.x, 0.02f, 0.98f) * map.width;
                    float oy = map.y + (1f - Mathf.Clamp(view.y, 0.02f, 0.98f)) * map.height;
                    float inset = 9f * scale;
                    destination = new Vector2(Mathf.Clamp(ox, bounds.xMin + inset, bounds.xMax - inset),
                        Mathf.Clamp(oy, bounds.yMin + inset, bounds.yMax - inset));
                    float width = _objectiveStyle.CalcSize(new GUIContent(order)).x + 6f * scale;
                    float height = 20f * scale;
                    float gap = 11f * scale;
                    float y = destination.y + gap;
                    if (y + height > bounds.yMax)
                    {
                        y = destination.y - gap - height;
                    }
                    objectiveLabel = Fit(new Rect(destination.x - width / 2f, y, width, height), bounds);
                }
            }

            for (int i = 0; i < labels.Count; i++)
            {
                Label label = labels[i];
                GUIStyle style = label.Own ? _ownStyle : _style;
                float width = Mathf.Max(34f * scale, style.CalcSize(new GUIContent(label.Code)).x + 16f * scale);
                label.Plate = PlaceLabel(labels, i, width, bounds, objectiveLabel, destination, scale);
                DrawLeader(label, team, scale);
            }

            // Draw the player's squad on top if a crowded area runs out of space.
            for (int i = labels.Count - 1; i >= 0; i--)
            {
                Label label = labels[i];
                Rect plate = label.Plate;
                HudStyle.Bar(plate, Ink, 1f);
                float accent = (label.Own ? 3f : 2f) * scale;
                HudStyle.Bar(new Rect(plate.x, plate.y, accent, plate.height), team, 0f);
                if (label.Own)
                {
                    HudStyle.Bar(new Rect(plate.x + accent, plate.yMax - scale, plate.width - accent, scale), team, 0f);
                }
                HudStyle.Text(new Rect(plate.x + accent, plate.y, plate.width - accent, plate.height),
                    label.Code, label.Own ? _ownStyle : _style, label.Own ? Color.white : Paper, 1f);
            }

            if (objectiveLabel.width > 0f)
            {
                DrawObjective(destination, objectiveLabel, order, scale);
            }
        }

        private static Rect Fit(Rect rect, Rect bounds)
        {
            rect.width = Mathf.Min(rect.width, bounds.width);
            rect.x = Mathf.Clamp(rect.x, bounds.xMin, bounds.xMax - rect.width);
            rect.y = Mathf.Clamp(rect.y, bounds.yMin, bounds.yMax - rect.height);
            return rect;
        }

        private static Rect PlaceLabel(List<Label> labels, int index, float width, Rect bounds,
            Rect objectiveLabel, Vector2 destination, float scale)
        {
            Vector2 anchor = labels[index].Anchor;
            float height = 22f * scale;
            float gap = 7f * scale;
            var preferred = new Rect(anchor.x + gap, anchor.y - height / 2f, width, height);
            var marker = new Rect(destination.x - 10f * scale, destination.y - 10f * scale, 20f * scale, 20f * scale);
            for (int row = 0; row <= 8; row++)
            {
                // Alternate below and above the anchor, checking both sides at each height.
                int offset = (row + 1) / 2 * (row % 2 == 0 ? -1 : 1);
                float y = preferred.y + offset * (height + 4f * scale);
                for (int side = 0; side < 2; side++)
                {
                    float x = side == 0 ? preferred.x : anchor.x - gap - width;
                    Rect plate = Fit(new Rect(x, y, width, height), bounds);
                    Rect clearance = Rect.MinMaxRect(plate.xMin - scale, plate.yMin - scale,
                        plate.xMax + scale, plate.yMax + scale);
                    if (clearance.Contains(anchor) ||
                        (objectiveLabel.width > 0f && (clearance.Overlaps(objectiveLabel) || clearance.Overlaps(marker))))
                    {
                        continue;
                    }

                    int j = 0;
                    while (j < index && !clearance.Overlaps(labels[j].Plate))
                    {
                        j++;
                    }
                    if (j == index)
                    {
                        return plate;
                    }
                }
            }
            return Fit(preferred, bounds);
        }

        private static void DrawLeader(Label label, Color team, float scale)
        {
            Vector2 anchor = label.Anchor;
            Rect plate = label.Plate;
            float x = Mathf.Clamp(anchor.x, plate.xMin, plate.xMax);
            float y = Mathf.Clamp(anchor.y, plate.yMin, plate.yMax);
            float stroke = Mathf.Max(1f, scale);
            if (x != anchor.x)
            {
                HudStyle.Bar(new Rect(Mathf.Min(anchor.x, x), anchor.y - stroke / 2f, Mathf.Abs(anchor.x - x), stroke),
                    team, 1f);
            }
            if (y != anchor.y)
            {
                HudStyle.Bar(new Rect(x - stroke / 2f, Mathf.Min(anchor.y, y), stroke, Mathf.Abs(anchor.y - y)),
                    team, 1f);
            }
        }

        private static void DrawObjective(Vector2 destination, Rect label, string order, float scale)
        {
            // Rotate a square around its centre to keep the diamond even at every HUD scale.
            Matrix4x4 matrix = GUI.matrix;
            try
            {
                GUIUtility.RotateAroundPivot(45f, destination);
                float side = 10f * scale;
                float stroke = Mathf.Max(1f, 1.5f * scale);
                float x = destination.x - side / 2f;
                float y = destination.y - side / 2f;
                // Draw the entire rim's outline first so it cannot cut into the gold corners.
                DrawObjectiveRim(x, y, side, stroke, new Color(0f, 0f, 0f, 0.75f), 1f);
                DrawObjectiveRim(x, y, side, stroke, Gold, 0f);
            }
            finally
            {
                GUI.matrix = matrix;
            }

            HudStyle.Text(label, order, _objectiveStyle, Gold, HudStyle.Outline(scale));
        }

        private static void DrawObjectiveRim(float x, float y, float side, float stroke, Color color, float outline)
        {
            float middle = side - 2f * stroke;
            HudStyle.Bar(new Rect(x, y, side, stroke), color, outline);
            HudStyle.Bar(new Rect(x, y + side - stroke, side, stroke), color, outline);
            HudStyle.Bar(new Rect(x, y + stroke, stroke, middle), color, outline);
            HudStyle.Bar(new Rect(x + side - stroke, y + stroke, stroke, middle), color, outline);
        }

        private sealed class Label
        {
            internal string Code;
            internal Vector2 Anchor;
            internal Rect Plate;
            internal bool Own;
        }
    }
}
