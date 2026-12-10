using Android.Views;
using AndroidX.Fragment.App;
using Google.Android.Material.FloatingActionButton;
using Google.Android.Material.Navigation;
using hajk.Fragments;

namespace hajk
{
    /// <summary>
    /// Switches the main screen between the map and the list of routes or tracks.
    /// The map fragment stays in the fragment container all the time. While a list is shown the map is invisible and
    /// the list fragment (Fragment_gpx) is added on top of it.
    /// The drawer entry of the list that is shown reads "Map", and takes the user back to the map.
    /// What is shown is read from the fragment manager, never from the titles of the drawer entries.
    /// </summary>
    internal static class ProcessFragmentChanges
    {
        /// <summary>
        /// The list that is shown instead of the map, or <c>null</c> if the map is shown.
        /// </summary>
        public static Models.GPXType? ShownList(FragmentActivity activity)
        {
            if (activity.SupportFragmentManager?.FindFragmentByTag(Fragment_Preferences.Fragment_GPX) == null)
            {
                return null;
            }

            return Fragment_gpx.GPXDisplay;
        }

        /// <summary>
        /// Handles a tap on the "Routes" or "Tracks" drawer entry: shows the list, or the map if that list is already shown.
        /// </summary>
        public static void ToggleList(FragmentActivity activity, Models.GPXType type)
        {
            if (ShownList(activity) == type)
            {
                ShowMap(activity);
            }
            else
            {
                ShowList(activity, type);
            }
        }

        /// <summary>
        /// Shows the map, and removes the list that was shown, if any.
        /// </summary>
        public static void ShowMap(FragmentActivity activity)
        {
            RemoveListFragment(activity.SupportFragmentManager);
            SetMapVisible(activity, true);
            UpdateNavigationMenu(activity, null);
        }

        /// <summary>
        /// Shows the list of routes or tracks instead of the map, replacing the list that was shown, if any.
        /// </summary>
        public static void ShowList(FragmentActivity activity, Models.GPXType type)
        {
            FragmentManager? fragmentManager = activity.SupportFragmentManager;
            if (fragmentManager == null)
            {
                Serilog.Log.Error("ProcessFragmentChanges - There is no fragment manager to show the list with");
                return;
            }

            //The list that is removed saves its scroll position for the list it shows when it pauses. So it must be gone before the type changes
            RemoveListFragment(fragmentManager);

            Fragment_gpx.GPXDisplay = type;
            fragmentManager.BeginTransaction()
                ?.Add(Resource.Id.fragment_container, new Fragment_gpx(), Fragment_Preferences.Fragment_GPX)
                ?.Commit();
            fragmentManager.ExecutePendingTransactions();

            SetMapVisible(activity, false);
            UpdateNavigationMenu(activity, type);
        }

        private static void RemoveListFragment(FragmentManager? fragmentManager)
        {
            Fragment? list = fragmentManager?.FindFragmentByTag(Fragment_Preferences.Fragment_GPX);
            if (fragmentManager == null || list == null)
            {
                return;
            }

            fragmentManager.BeginTransaction()
                ?.Remove(list)
                ?.Commit();
            fragmentManager.ExecutePendingTransactions();
        }

        /// <summary>
        /// Shows or hides the map, and the buttons that only make sense on the map.
        /// </summary>
        private static void SetMapVisible(FragmentActivity activity, bool visible)
        {
            ViewStates state = visible ? ViewStates.Visible : ViewStates.Invisible;

            var mapControl = Fragment_map.MapControl;
            if (mapControl != null)
            {
                mapControl.Visibility = state;
            }

            foreach (int buttonId in new[] { Resource.Id.fabCompass, Resource.Id.fabCamera })
            {
                FloatingActionButton? button = activity.FindViewById<FloatingActionButton>(buttonId);
                if (button != null)
                {
                    button.Visibility = state;
                }
            }
        }

        /// <summary>
        /// The drawer entry of the list that is shown reads "Map". The other entries read as they normally do.
        /// </summary>
        private static void UpdateNavigationMenu(FragmentActivity activity, Models.GPXType? shownList)
        {
            NavigationView? navigationView = activity.FindViewById<NavigationView>(Resource.Id.nav_view);

            SetEntry(navigationView, Resource.Id.nav_routes, shownList == Models.GPXType.Route, Resource.String.Routes, Resource.Drawable.route);
            SetEntry(navigationView, Resource.Id.nav_tracks, shownList == Models.GPXType.Track, Resource.String.Tracks, Resource.Drawable.track);
        }

        private static void SetEntry(NavigationView? navigationView, int entryId, bool showsMap, int title, int icon)
        {
            IMenuItem? entry = navigationView?.Menu?.FindItem(entryId);
            if (entry == null)
            {
                return;
            }

            entry.SetTitle(showsMap ? Resource.String.Map : title);
            entry.SetIcon(showsMap ? Resource.Drawable.maps : icon);
        }
    }
}
