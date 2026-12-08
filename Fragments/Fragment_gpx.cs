//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and brought up to standard. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using hajk.Adapter;

namespace hajk.Fragments
{
    public class Fragment_gpx : AndroidX.Fragment.App.Fragment
    {
        private RecyclerView.LayoutManager? mLayoutManager;
        private static readonly Dictionary<Models.GPXType, IParcelable?> _scrollStates = new();

        public static GpxAdapter? mAdapter;
        public static Models.GPXType GPXDisplay = Models.GPXType.Route;

        public override void OnPause()
        {
            base.OnPause();

            //Save scrollstate
            _scrollStates[GPXDisplay] = mLayoutManager?.OnSaveInstanceState();
        }

        public override void OnResume()
        {
            base.OnResume();

            //Restore scrollstate
            if (_scrollStates.TryGetValue(GPXDisplay, out IParcelable? savedState) && savedState != null)
            {
                mLayoutManager?.OnRestoreInstanceState(savedState);
            }
        }

        public override Android.Views.View? OnCreateView(LayoutInflater inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            try
            {
                Android.Views.View? view = inflater.Inflate(Resource.Layout.fragment_gpx, container, false);
                if (view?.Context == null)
                {
                    return view;
                }

                //Spinner - Sort Ascending or Descending
                SetupSpinner(view, Resource.Id.spinnerSortedBy, Fragment_Preferences.SortByOrder, GpxData.SortingOrderKey, (int)Fragment_Preferences.GPXSortingOrder);

                //Spinner - Sort by name, length, date etc
                SetupSpinner(view, Resource.Id.spinnerSelection, Fragment_Preferences.SortByOptions, GpxData.SortingChoiceKey, Fragment_Preferences.GPXSortingChoice);

                //Menu
                TextView? options = view.FindViewById<TextView>(Resource.Id.textViewGPXOptions);
                if (options != null)
                {
                    options.Click += (_, _) => ShowOptionsMenu(view, options);
                }

                //RecycleView
                RecyclerView? recyclerView = view.FindViewById<RecyclerView>(Resource.Id.recyclerView);
                if (recyclerView != null)
                {
                    mLayoutManager = new LinearLayoutManager(view.Context);
                    recyclerView.SetLayoutManager(mLayoutManager);
                    recyclerView.Visibility = ViewStates.Visible;

                    mAdapter = new GpxAdapter(new GpxData(GPXDisplay));
                    recyclerView.SetAdapter(mAdapter);
                }

                return view;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx - OnCreateView()");
            }

            return null;
        }

        /// <summary>
        /// Fills a spinner, selects the saved choice, and saves and applies a new choice.
        /// </summary>
        private static void SetupSpinner(Android.Views.View view, int spinnerId, string[] options, string preferenceKey, int defaultChoice)
        {
            Spinner? spinner = view.FindViewById<Spinner>(spinnerId);
            if (spinner == null || view.Context == null)
            {
                return;
            }

            var adapter = new ArrayAdapter<string>(view.Context, Android.Resource.Layout.SimpleSpinnerItem, options);
            adapter.SetDropDownViewResource(Android.Resource.Layout.SimpleSpinnerDropDownItem);
            spinner.Adapter = adapter;
            spinner.SetSelection(Preferences.Get(preferenceKey, defaultChoice));

            spinner.ItemSelected += (_, e) =>
            {
                //Selecting the saved choice while the spinner is set up is not a change
                if (e.Position == Preferences.Get(preferenceKey, defaultChoice))
                {
                    return;
                }

                Preferences.Set(preferenceKey, e.Position);
                mAdapter?.UpdateItems(GPXDisplay);
            };
        }

        private static void ShowOptionsMenu(Android.Views.View view, TextView anchor)
        {
            try
            {
                PopupMenu popup = new(view.Context, anchor);
                popup.Inflate(Resource.Menu.menu_rt);

                if (popup.Menu == null)
                {
                    return;
                }

                popup.MenuItemClick += (_, args) =>
                {
                    if (args?.Item?.ItemId == Resource.Id.BulkDownload)
                    {
                        Utilities.BulkDownload.RunBulkDownload();
                    }
                };

                popup.Show();
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Fragment_gpx - ShowOptionsMenu()");
            }
        }
    }
}
