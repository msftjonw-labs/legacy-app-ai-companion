using LegacyAI.Contracts;

namespace LegacyAI.BusinessRules;

public static class RestaurantMappingSuggestions
{
    public static IReadOnlyDictionary<string, EntityMapping> Suggest(IReadOnlyDictionary<string, IReadOnlyList<string>> schema)
    {
        var shapes = new Dictionary<string, Dictionary<string, string[]>>
        {
            ["reservations"] = new()
            {
                ["id"] = ["Id", "ReservationId", "reservation_id"],
                ["startsAt"] = ["StartsAt", "starts_at", "reservation_time"],
                ["guests"] = ["Guests", "party_size", "covers"]
            },
            ["staffShifts"] = new()
            {
                ["id"] = ["Id", "ShiftId", "shift_id"],
                ["startsAt"] = ["StartsAt", "starts_at", "shift_start"],
                ["endsAt"] = ["EndsAt", "ends_at", "shift_end"],
                ["role"] = ["Role", "job_role"]
            },
            ["inventory"] = new()
            {
                ["id"] = ["Id", "ItemId", "item_id"],
                ["name"] = ["Name", "item_name"],
                ["quantity"] = ["Quantity", "stock_quantity"],
                ["unitsPerCover"] = ["UnitsPerCover", "units_per_cover"]
            }
        };
        var suggestions = new Dictionary<string, EntityMapping>();
        foreach (var (entity, fields) in shapes)
        {
            foreach (var (collection, columns) in schema.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
            {
                var mapping = new Dictionary<string, string>();
                foreach (var (canonical, aliases) in fields)
                {
                    var column = columns.FirstOrDefault(c => aliases.Contains(c, StringComparer.OrdinalIgnoreCase));
                    if (column is not null) mapping[canonical] = column;
                }
                if (mapping.Count != fields.Count) continue;
                if (entity == "reservations")
                {
                    var menu = columns.FirstOrDefault(c => c.Equals("MenuItem", StringComparison.OrdinalIgnoreCase) ||
                                                           c.Equals("menu_item", StringComparison.OrdinalIgnoreCase));
                    if (menu is not null) mapping["menuItem"] = menu;
                }
                suggestions[entity] = new() { Collection = collection, Fields = mapping };
                break;
            }
        }
        return suggestions;
    }
}
