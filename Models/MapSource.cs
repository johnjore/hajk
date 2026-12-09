//AI-OVERHAULED (Claude, 2026-12-09): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
namespace hajk.Models
{
    /// <summary>
    /// A tile server that can be selected as the map source in the preferences.
    /// </summary>
    /// <param name="Name">The name shown in the preferences. It is also the name of the offline tile database (<c>Name</c>.mbtiles).</param>
    /// <param name="BaseUrl">The tile URL with the {z}/{x}/{y} placeholders, without the token. For the Custom source it is the name of the preference that holds the URL.</param>
    /// <param name="Token">The token that is added after <paramref name="BaseUrl"/>. For Mapbox, Thunderforest, Stadia Maps and Custom it is the name of the preference that holds the token.</param>
    public sealed record MapSource(string Name, string BaseUrl, string Token);
}
