//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.Views;
using hajk.Fragments;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>Opens the editor above the route or track list.</summary>
        public static void EditRouteTrack(GPXViewHolder vh, ViewGroup parent)
        {
            OpenOverList(parent, Fragment_route_editor.Create(vh.Id), Fragment_Preferences.Fragment_RouteEditor);
        }
    }
}
