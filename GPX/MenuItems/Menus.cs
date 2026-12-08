//AI-OVERHAULED (Claude, 2026-12-07): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.Content;
using Android.Views;
using Android.Widget;
using Serilog;
using SharpGPX;
using SharpGPX.GPX1_1;
using System.Globalization;

namespace hajk.GPX
{
    /// <summary>
    /// The actions in the popup menu of a route or track in the list (one file per action), and what they share.
    /// <para>
    /// The actions run on the UI thread and are awaited by the menu handler. They must never block on the database (.Result / .Wait()):
    /// the awaited call continues on the UI thread, so blocking it would deadlock the app.
    /// The list reuses its views while scrolling, so an action reads what it needs from the view holder before its first await.
    /// </para>
    /// </summary>
    internal static partial class Menus
    {
        private const string FallbackExportFileName = "export";

        /// <summary>
        /// Asks for a file name, and calls <paramref name="onSubmit"/> with what the user entered when the dialog is submitted.
        /// </summary>
        /// <param name="parent">The list, for the context and the layout parameters of the dialog</param>
        /// <param name="suggestedName">The name the dialog starts with</param>
        /// <param name="onSubmit">Does the work. It is awaited, and a failure is logged and reported to the user</param>
        private static void ShowFileNameDialog(ViewGroup parent, string suggestedName, Func<string, Task> onSubmit)
        {
            Context? context = parent.Context;
            if (context == null)
            {
                return;
            }

            Android.Views.View? view = LayoutInflater.From(context)?.Inflate(Resource.Layout.get_userinput, parent, false);
            EditText? input = view?.FindViewById<EditText>(Resource.Id.editText);
            if (view == null || input == null)
            {
                Log.Error("Menus - The dialog to enter the file name could not be created");
                ShowToast("Unable to ask for the file name");
                return;
            }

            input.Text = suggestedName;

            //An exception in an async event handler would crash the app, so it is caught here
            async void OnSubmit(object? sender, DialogClickEventArgs args)
            {
                try
                {
                    await onSubmit(input.Text ?? string.Empty);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Menus - Failed to export '{Name}'", input.Text);
                    ShowToast("Failed to export");
                }
            }

            var builder = new AndroidX.AppCompat.App.AlertDialog.Builder(context);
            builder.SetView(view);
            builder.SetCancelable(false)
                .SetPositiveButton(Resource.String.Submit, OnSubmit)
                .SetNegativeButton(Resource.String.Cancel, (_, _) => { });

            builder.Create()?.Show();
        }

        /// <summary>
        /// The name of the file to share: what the user entered, or if that is empty, the name of the route or track. Always with the extension.
        /// Only a trailing <paramref name="extension"/> is removed from the name, as a name such as "Mt. Buller" contains a dot.
        /// </summary>
        private static string CreateExportFileName(string? requestedName, string? routeName, string extension)
        {
            string name = FileNameSanitizer.RemoveExtension(requestedName?.Trim(), extension);
            string fallback = FileNameSanitizer.Sanitize(routeName, FallbackExportFileName);

            return FileNameSanitizer.Sanitize(name, fallback) + extension;
        }

        /// <summary>
        /// The name the file name dialog starts with: today's date and the name of the route or track.
        /// </summary>
        private static string CreateSuggestedFileName(string? routeName)
        {
            return FileNameSanitizer.Sanitize(DateTime.Now.ToString("yyMMdd", CultureInfo.InvariantCulture) + "-" + routeName);
        }

        /// <summary>
        /// The first point of the first route, or if there are no routes, of the first track.
        /// </summary>
        /// <returns>The point, or <c>null</c> if there are no points</returns>
        private static wptType? GetStartPoint(GpxClass gpx)
        {
            return gpx.Routes.SelectMany(route => route.rtept).FirstOrDefault()
                ?? gpx.Tracks.SelectMany(track => track.trkseg).SelectMany(segment => segment.trkpt).FirstOrDefault();
        }

        /// <summary>
        /// Shows a message to the user. Can be called from any thread.
        /// </summary>
        private static void ShowToast(string message)
        {
            MainThread.BeginInvokeOnMainThread(() => Toast.MakeText(Platform.AppContext, message, ToastLength.Long)?.Show());
        }
    }
}
