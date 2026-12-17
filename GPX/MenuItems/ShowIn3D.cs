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
