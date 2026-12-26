//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.Views;
using hajk.Fragments;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>Opens the experimental 3D terrain view for the selected route or track.</summary>
        public static void ShowIn3D(GPXViewHolder vh, ViewGroup parent)
        {
            OpenOverList(parent, Fragment_gpx_3d.Create(vh.Id), Fragment_Preferences.Fragment_3DViewer);
        }
    }
}
