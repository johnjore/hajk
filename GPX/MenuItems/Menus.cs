//AI-REVIEWED 2026-12-26 (note for Claude): reviewed for code quality. Do not pick this file again unless it has changed since.
using Android.Content;
using Android.Views;
using Android.Widget;
using hajk.Data;
using hajk.Models;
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
        private static readonly string FallbackExportFileName = Platform.AppContext.GetString(Resource.String.export_filename);

        /// <summary>
        /// Reads a route or track that has GPX data. If there is none, it is logged and the user is told.
        /// </summary>
        /// <param name="failureMessageId">The string resource of the message to show when there is none</param>
        /// <returns>The record and its GPX, or <c>null</c> if there is none</returns>
        private static async Task<(GPXDataRouteTrack Record, string GpxXml)?> GetRouteTrackWithGpxAsync(int id, int failureMessageId)
        {
            GPXDataRouteTrack? record = await RouteDatabase.GetRouteTrackAsync(id);
            if (record?.GPX == null)
            {
                Log.Error("Menus - Route or track {Id} does not exist, or has no GPX data", id);
                ShowToast(Platform.AppContext.GetString(failureMessageId));
                return null;
            }

            return (record, record.GPX);
        }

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
                ShowToast(Platform.AppContext.GetString(Resource.String.unable_to_ask_file_name));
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
                    ShowToast(Platform.AppContext.GetString(Resource.String.failed_to_export));
                }
            }

            var builder = new AndroidX.AppCompat.App.AlertDialog.Builder(context);
            builder.SetView(view);
            builder.SetCancelable(false);
            builder.SetPositiveButton(Resource.String.Submit, OnSubmit);
            builder.SetNegativeButton(Resource.String.Cancel, (_, _) => { });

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
