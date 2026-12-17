using Android.Views;
using AndroidX.Fragment.App;
using hajk.Fragments;

namespace hajk.GPX
{
    internal static partial class Menus
    {
        /// <summary>Opens the experimental 3D terrain view for the selected route or track.</summary>
        public static void ShowIn3D(GPXViewHolder vh, ViewGroup parent)
        {
            if (parent.Context is not FragmentActivity activity)
            {
                Serilog.Log.Error("Menus - The 3D viewer requires a FragmentActivity");
                return;
            }

            FragmentManager? manager = activity.SupportFragmentManager;
            Fragment? list = manager?.FindFragmentByTag(Fragment_Preferences.Fragment_GPX);
            if (manager == null || list == null)
            {
                Serilog.Log.Error("Menus - The route or track list is not available to open the 3D viewer");
                return;
            }

            FragmentManager activeManager = manager;
            Fragment activeList = list;
            Android.Views.View? compassButton = activity.FindViewById<Android.Views.View>(Resource.Id.fabCompass);
            Android.Views.View? cameraButton = activity.FindViewById<Android.Views.View>(Resource.Id.fabCamera);
            if (compassButton != null) compassButton.Visibility = Android.Views.ViewStates.Gone;
            if (cameraButton != null) cameraButton.Visibility = Android.Views.ViewStates.Gone;

            FragmentTransaction transaction = activeManager.BeginTransaction();
            transaction.Hide(activeList);
            transaction.Add(Resource.Id.fragment_container, Fragment_gpx_3d.Create(vh.Id), "gpx-3d");
            transaction.AddToBackStack("gpx-3d");
            transaction.Commit();
        }
    }
}
