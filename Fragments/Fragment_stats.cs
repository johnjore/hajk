using Android.OS;
using Android.Views;
using Serilog;

namespace hajk.Fragments
{
    /// <summary>
    /// Placeholder for a statistics screen. Its layout is empty, and nothing in the app opens this fragment yet.
    /// </summary>
    public class Fragment_stats : AndroidX.Fragment.App.Fragment
    {
        public override Android.Views.View? OnCreateView(LayoutInflater? inflater, ViewGroup? container, Bundle? savedInstanceState)
        {
            try
            {
                Android.Views.View? view = inflater?.Inflate(Resource.Layout.fragment_stats, container, false);
                view?.SetBackgroundColor(Android.Graphics.Color.White);

                return view;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Fragment_stats - Failed to create the view");
                return null;
            }
        }
    }
}
