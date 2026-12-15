using Android.Views;
using AndroidX.Fragment.App;
using hajk.Fragments;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>Opens the editor above the route or track list.</summary>
        public static void EditRouteTrack(GPXViewHolder vh, ViewGroup parent)
        {
            if (parent.Context is not FragmentActivity activity)
            {
                Serilog.Log.Error("Menus - The route editor requires a FragmentActivity");
                return;
            }

            FragmentManager? manager = activity.SupportFragmentManager;
            Fragment? list = manager?.FindFragmentByTag(Fragment_Preferences.Fragment_GPX);
            if (manager == null || list == null)
            {
                Serilog.Log.Error("Menus - The route or track list is not available to open the editor");
                return;
            }

            manager.BeginTransaction()
                .Hide(list)
                .Add(Resource.Id.fragment_container, Fragment_route_editor.Create(vh.Id), "route-editor")
                .AddToBackStack("route-editor")
                .Commit();
        }
    }
}
