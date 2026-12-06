//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Android.Content;

namespace hajk
{
    /// <summary>
    /// Shares files with other apps. The files are made in <see cref="Fragment_Preferences.ShareFolder"/>, which is emptied at startup.
    /// </summary>
    internal static class Share
    {
        private const string DefaultMimeType = "application/gpx+xml";

        /// <summary>
        /// Opens the share sheet for a file. The file must be in <see cref="Fragment_Preferences.ShareFolder"/>, as that is the folder the
        /// file provider (Resources/Xml/file_paths.xml) hands out.
        /// </summary>
        /// <returns>True if the share sheet was opened</returns>
        public static bool ShareFile(Context context, string filePath, string mimeType = DefaultMimeType)
        {
            try
            {
                Java.IO.File file = new(filePath);
                if (!file.Exists())
                {
                    Serilog.Log.Error("Share - The file '{File}' does not exist", filePath);
                    return false;
                }

                string authority = context.PackageName + ".fileprovider";
                Android.Net.Uri? fileUri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, authority, file);

                Intent shareIntent = new(Intent.ActionSend);
                shareIntent.SetType(mimeType);
                shareIntent.PutExtra(Intent.ExtraStream, fileUri);
                shareIntent.AddFlags(ActivityFlags.GrantReadUriPermission);

                Intent? chooser = Intent.CreateChooser(shareIntent, "Share using...");
                if (chooser == null)
                {
                    Serilog.Log.Error("Share - Failed to create the share sheet for '{File}'", filePath);
                    return false;
                }

                //Needed when the context is not an activity
                chooser.AddFlags(ActivityFlags.NewTask);
                context.StartActivity(chooser);

                return true;
            }
            catch (Exception ex)
            {
                //For example a file outside the folders in file_paths.xml (IllegalArgumentException)
                Serilog.Log.Error(ex, "Share - Failed to share '{File}'", filePath);
                return false;
            }
        }

        /// <summary>
        /// Makes sure the share folder exists, and deletes everything in it. A file that can not be deleted is left, and logged.
        /// </summary>
        public static void CleanSharefolder()
        {
            Directory.CreateDirectory(Fragment_Preferences.ShareFolder);

            foreach (string fileName in Directory.GetFiles(Fragment_Preferences.ShareFolder))
            {
                try
                {
                    Serilog.Log.Information("Share - Deleting '{File}'", fileName);
                    System.IO.File.Delete(fileName);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Share - Failed to delete '{File}'", fileName);
                }
            }
        }
    }
}
