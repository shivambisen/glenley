using System;
using System.Collections.Generic;
using System.Linq;

namespace CarsonCore
{
    /// <summary>One building type and the room types it offers (its own + the shared common spaces).</summary>
    public sealed class BuildingType
    {
        public string Key;
        public string Display;
        public string[] OwnRoomTypes;
    }

    /// <summary>
    /// Building-type → room-type taxonomy plus the shared "common spaces" set, per
    /// room-types-and-furnishing.md §2. Extensible: add a <see cref="BuildingType"/> entry or a
    /// display, not code. Room types are keys; <see cref="Display"/> gives their labels.
    /// </summary>
    public static class RoomTaxonomy
    {
        /// <summary>Spaces available under every building type.</summary>
        public static readonly string[] CommonSpaces =
        {
            "toilet", "kitchen", "conference", "meeting", "waiting", "lobby", "corridor",
            "stair-core", "store", "server-room", "icu", "parking-lot", "solar-grid",
            "water-tank", "mep-shaft",
        };

        public static readonly BuildingType[] Buildings =
        {
            new BuildingType { Key = "residential", Display = "Residential",
                OwnRoomTypes = new[] { "living", "dining", "master-bed", "bedroom", "kitchen", "toilet", "balcony", "study", "store" } },
            new BuildingType { Key = "hotel", Display = "Hotel",
                OwnRoomTypes = new[] { "guest-room", "lounge", "lobby", "restaurant", "bar", "conference", "spa", "boh" } },
            new BuildingType { Key = "hospital", Display = "Hospital / Healthcare",
                OwnRoomTypes = new[] { "ward", "icu", "ot", "consultation", "waiting", "nurse-station", "pharmacy", "toilet" } },
            new BuildingType { Key = "office", Display = "Office / Commercial",
                OwnRoomTypes = new[] { "workstations", "cabin", "conference", "meeting", "reception", "pantry", "server-room", "toilet" } },
            new BuildingType { Key = "gym", Display = "Gym / Fitness",
                OwnRoomTypes = new[] { "workout", "cardio", "free-weights", "locker", "reception", "shower-toilet" } },
            new BuildingType { Key = "retail", Display = "Retail / Mall",
                OwnRoomTypes = new[] { "shop", "food-court", "atrium", "toilet", "parking" } },
            new BuildingType { Key = "education", Display = "Education",
                OwnRoomTypes = new[] { "classroom", "lab", "library", "auditorium", "staff-room" } },
            new BuildingType { Key = "parking", Display = "Parking / Infra",
                OwnRoomTypes = new[] { "parking-lot", "bike-parking", "ramp", "ev-bay" } },
        };

        private static readonly Dictionary<string, string> Displays =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // residential
            { "living", "Living" }, { "dining", "Dining" }, { "master-bed", "Master bedroom" },
            { "bedroom", "Bedroom" }, { "kitchen", "Kitchen" }, { "toilet", "Toilet / Bath" },
            { "balcony", "Balcony" }, { "study", "Study" }, { "store", "Store" },
            // hotel
            { "guest-room", "Guest room" }, { "lounge", "Sitting / Lounge" }, { "lobby", "Lobby / Reception" },
            { "restaurant", "Restaurant" }, { "bar", "Bar" }, { "conference", "Conference hall" },
            { "spa", "Spa" }, { "boh", "Back-of-house" },
            // hospital
            { "ward", "Ward" }, { "icu", "ICU" }, { "ot", "Operating theatre" },
            { "consultation", "Consultation" }, { "waiting", "Waiting area" },
            { "nurse-station", "Nurse station" }, { "pharmacy", "Pharmacy" },
            // office
            { "workstations", "Open workstations" }, { "cabin", "Private cabin" }, { "meeting", "Meeting room" },
            { "reception", "Reception / Waiting" }, { "pantry", "Pantry" }, { "server-room", "Server room" },
            // gym
            { "workout", "Workout floor" }, { "cardio", "Cardio" }, { "free-weights", "Free weights" },
            { "locker", "Locker room" }, { "shower-toilet", "Shower / Toilet" },
            // retail
            { "shop", "Shop unit" }, { "food-court", "Food court" }, { "atrium", "Atrium" }, { "parking", "Parking" },
            // education
            { "classroom", "Classroom" }, { "lab", "Lab" }, { "library", "Library" },
            { "auditorium", "Auditorium" }, { "staff-room", "Staff room" },
            // parking / infra + common extras
            { "parking-lot", "Parking lot" }, { "bike-parking", "Bike parking" }, { "ramp", "Ramp" },
            { "ev-bay", "EV bay" }, { "corridor", "Corridor / Circulation" }, { "stair-core", "Lift / Stair core" },
            { "solar-grid", "Solar-panel grid" }, { "water-tank", "Water tank" }, { "mep-shaft", "MEP shaft" },
        };

        /// <summary>Display label for a room-type key (falls back to the key).</summary>
        public static string Display(string roomTypeKey)
        {
            if (string.IsNullOrEmpty(roomTypeKey))
                return "";
            return Displays.TryGetValue(roomTypeKey, out string d) ? d : roomTypeKey;
        }

        public static string BuildingDisplay(string key)
            => Buildings.FirstOrDefault(b => string.Equals(b.Key, key, StringComparison.OrdinalIgnoreCase))?.Display ?? key;

        public static BuildingType Building(string key)
            => Buildings.FirstOrDefault(b => string.Equals(b.Key, key, StringComparison.OrdinalIgnoreCase));

        /// <summary>The room types a building offers: its own first, then common spaces not already listed.</summary>
        public static List<string> RoomTypesFor(string buildingKey)
        {
            BuildingType b = Building(buildingKey);
            var list = new List<string>();
            if (b != null)
                list.AddRange(b.OwnRoomTypes);
            foreach (string c in CommonSpaces)
                if (!list.Contains(c))
                    list.Add(c);
            return list;
        }

        public static bool IsKnownRoomType(string key) => Displays.ContainsKey(key ?? "");
    }
}
