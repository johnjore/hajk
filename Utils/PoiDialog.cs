using Android.App;
using Android.Content;
using Android.Util;
using Android.Views;
using Android.Widget;
using AView = Android.Views.View;
using AViewGroup = Android.Views.ViewGroup;

namespace hajk
{
    /// <summary>
    /// What the user did in the <see cref="PoiDialog"/>.
    /// Cancel, back and tapping outside the dialog all give Confirmed = false and Saved = false.
    /// </summary>
    /// <param name="Confirmed">True when the positive button was pressed</param>
    /// <param name="Selected">The entry selected in the dropdown. Null when the dialog was cancelled</param>
    /// <param name="KeptCurrent">
    /// True when editing and the "current symbol" entry was left selected, that is: the symbol of the POI (null or not in
    /// <see cref="POISymbols"/>) must NOT be overwritten
    /// </param>
    /// <param name="Saved">True when the neutral button was pressed. Only possible if a neutral button was asked for</param>
    /// <param name="Name">The text in the Name field, exactly as entered. Empty when cancelled</param>
    /// <param name="Description">The text in the Description field, exactly as entered. Empty when cancelled</param>
    public sealed record PoiDialogResult(
        bool Confirmed,
        POISymbol? Selected,
        bool KeptCurrent = false,
        bool Saved = false,
        string Name = "",
        string Description = "");

    /// <summary>
    /// A dialog for a POI: a message, the Name (single line), the Description (multiline) and the symbol (dropdown),
    /// with up to three buttons. The symbols and their icons come from <see cref="POISymbols"/>. The icons are
    /// embedded resources of this assembly.
    /// </summary>
    /// <param name="activity">Activity to show the dialog on. When it is null or finishing, the current activity is used.</param>
    public sealed class PoiDialog(Activity? activity)
    {
        private const int MaxDescriptionLines = 6;
        private const int MinDescriptionLines = 3;

        /// <summary>
        /// Shows the dialog.
        /// </summary>
        /// <param name="title">Title of the dialog</param>
        /// <param name="message">Text above the fields</param>
        /// <param name="selectedSymbol">The symbol to preselect. Use the symbol of the POI when editing</param>
        /// <param name="editing">
        /// When true and <paramref name="selectedSymbol"/> is null or not in <see cref="POISymbols"/>, an extra first entry for the
        /// current value is added and preselected, so a button press without touching the dropdown does not change the symbol of the
        /// POI (see <see cref="PoiDialogResult.KeptCurrent"/>). When false, the first symbol is preselected in that case
        /// </param>
        /// <param name="positiveText">Text of the positive button, reported as <see cref="PoiDialogResult.Confirmed"/></param>
        /// <param name="negativeText">Text of the negative button</param>
        /// <param name="neutralText">Text of an optional third button, reported as <see cref="PoiDialogResult.Saved"/></param>
        /// <param name="cancelable">True if back and tapping outside the dialog may close it</param>
        /// <param name="initialName">The text the Name field starts with. Use the name of the POI when editing</param>
        /// <param name="initialDescription">The text the Description field starts with. Use the description of the POI when editing</param>
        /// <returns>What the user did, or <c>null</c> if the dialog could not be shown or its activity was destroyed</returns>
        public async Task<PoiDialogResult?> ShowAsync(
            string title,
            string message,
            string? selectedSymbol = null,
            bool editing = false,
            string? positiveText = null,
            string? negativeText = null,
            string? neutralText = null,
            bool cancelable = false,
            string? initialName = null,
            string? initialDescription = null)
        {
            if (POISymbols.All.Count == 0)
            {
                Serilog.Log.Error("PoiDialog - POISymbols is empty");
                return null;
            }

            //A copy, so the placeholder for an unknown symbol can not end up in POISymbols
            List<POISymbol> symbols = [.. POISymbols.All];

            int selectedIndex = symbols.FindIndex(entry => string.Equals(entry.Symbol, selectedSymbol, StringComparison.OrdinalIgnoreCase));
            bool hasPlaceholder = editing && selectedIndex < 0;
            if (hasPlaceholder)
            {
                //Editing a POI without a symbol, or with one that is not in the list: add an entry for it, so it can be kept as it is
                symbols.Insert(0, new POISymbol(selectedSymbol ?? Android.App.Application.Context.GetString(Resource.String.poi_symbol_none), POISymbols.DefaultIcon));
                selectedIndex = 0;
            }
            else if (selectedIndex < 0)
            {
                selectedIndex = 0;
            }

            Activity? target = await MessageDialog.GetUsableActivityAsync(activity);
            if (target == null)
            {
                Serilog.Log.Information("PoiDialog - No usable activity to show '{Title}'", title);
                return null;
            }

            positiveText ??= target.GetString(Resource.String.Ok);
            negativeText ??= target.GetString(Resource.String.Cancel);

            //The awaiting code must not resume on the UI thread from inside a button click
            TaskCompletionSource<PoiDialogResult?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

            //All views must be created on the UI thread
            MainThread.BeginInvokeOnMainThread(() =>
            {
                try
                {
                    EditText nameEdit = CreateNameEdit(target, initialName);
                    EditText descriptionEdit = CreateDescriptionEdit(target, initialDescription);

                    Spinner spinner = new(target)
                    {
                        Adapter = new PoiSymbolAdapter(target, symbols),
                    };
                    spinner.SetSelection(selectedIndex);

                    //The dialog can get taller than the screen (message, three fields and the keyboard), so it scrolls
                    Android.Widget.ScrollView content = CreateContent(target, message, nameEdit, descriptionEdit, spinner);

                    //The result for a button that carries the contents of the dialog (positive and neutral)
                    PoiDialogResult BuildResult(bool confirmed, bool saved)
                    {
                        int position = spinner.SelectedItemPosition;
                        POISymbol? selected = position >= 0 && position < symbols.Count ? symbols[position] : null;
                        bool keptCurrent = hasPlaceholder && position == 0;

                        return new PoiDialogResult(confirmed, selected, keptCurrent, saved, nameEdit.Text ?? string.Empty, descriptionEdit.Text ?? string.Empty);
                    }

                    AlertDialog.Builder builder = new(target);
                    builder.SetTitle(title);
                    builder.SetView(content);
                    builder.SetCancelable(cancelable);
                    builder.SetPositiveButton(positiveText, (_, _) => completion.TrySetResult(BuildResult(confirmed: true, saved: false)));

                    if (!string.IsNullOrEmpty(neutralText))
                    {
                        builder.SetNeutralButton(neutralText, (_, _) => completion.TrySetResult(BuildResult(confirmed: false, saved: true)));
                    }

                    builder.SetNegativeButton(negativeText, (_, _) => completion.TrySetResult(new PoiDialogResult(false, null)));

                    AlertDialog? dialog = builder.Create();
                    if (dialog == null)
                    {
                        completion.TrySetResult(null);
                        return;
                    }

                    //Back, tapping outside the dialog, or the dialog being closed by something else. A pressed button has already set the result
                    dialog.DismissEvent += (_, _) => completion.TrySetResult(new PoiDialogResult(false, null));

                    //Keep the buttons and the focused field visible when the keyboard opens
                    dialog.Window?.SetSoftInputMode(SoftInput.AdjustResize);
                    dialog.Show();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "PoiDialog - Failed to show '{Title}'", title);
                    completion.TrySetResult(null);
                }
            });

            return await MessageDialog.WaitForAnswerAsync(target, completion, null);
        }

        private static EditText CreateNameEdit(Context context, string? initialName)
        {
            EditText nameEdit = new(context)
            {
                Hint = Android.App.Application.Context.GetString(Resource.String.poi_name_hint),
                Text = initialName ?? string.Empty,
                InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextFlagCapSentences,
            };
            nameEdit.SetSingleLine(true);

            return nameEdit;
        }

        /// <summary>
        /// The Description field is multiline. It starts at 3 lines, grows to 6 and then scrolls inside the field.
        /// </summary>
        private static EditText CreateDescriptionEdit(Context context, string? initialDescription)
        {
            EditText descriptionEdit = new(context)
            {
                Hint = Android.App.Application.Context.GetString(Resource.String.poi_description_hint),
                Text = initialDescription ?? string.Empty,
                InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextFlagMultiLine | Android.Text.InputTypes.TextFlagCapSentences,
                Gravity = GravityFlags.Top | GravityFlags.Start,
            };
            descriptionEdit.SetMinLines(MinDescriptionLines);
            descriptionEdit.SetMaxLines(MaxDescriptionLines);

            //An EditText created in code has no scrollbar drawable (normally it is created from XML attributes), so by default no
            //scrollbar is ever drawn. Turning the fading off without a scrollbar drawable crashes when the scrollbar is drawn
            //(ScrollBarDrawable.mutate() on null). Setting a thumb drawable creates the scrollbar drawable (Android 10 / API 29 and
            //later), so that is done first, and then the scrollbar is kept visible while the text is longer than the field.
            //Before Android 10 the scrollbar properties are left alone: no scrollbar, but no crash either.
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                Android.Graphics.Drawables.GradientDrawable thumb = new();
                thumb.SetShape(Android.Graphics.Drawables.ShapeType.Rectangle);
                thumb.SetCornerRadius(ToPixels(context, 2));
                thumb.SetColor(Android.Graphics.Color.Argb(160, 128, 128, 128).ToArgb());
                thumb.SetSize(ToPixels(context, 4), -1);

                descriptionEdit.VerticalScrollbarThumbDrawable = thumb;
                descriptionEdit.VerticalScrollBarEnabled = true;
                descriptionEdit.ScrollBarStyle = ScrollbarStyles.InsideInset;
                descriptionEdit.ScrollbarFadingEnabled = false;
            }

            //The dialog content sits in a ScrollView, which would take over a vertical drag.
            //When the text is longer than the field, let the field scroll its own text instead.
            descriptionEdit.Touch += (_, e) =>
            {
                if (descriptionEdit.LineCount > descriptionEdit.MaxLines)
                {
                    descriptionEdit.Parent?.RequestDisallowInterceptTouchEvent(true);
                }

                e.Handled = false;
            };

            return descriptionEdit;
        }

        private static Android.Widget.ScrollView CreateContent(Context context, string message, EditText nameEdit, EditText descriptionEdit, Spinner spinner)
        {
            LinearLayout layout = new(context)
            {
                Orientation = Android.Widget.Orientation.Vertical,
            };
            layout.SetPadding(ToPixels(context, 24), ToPixels(context, 12), ToPixels(context, 24), ToPixels(context, 8));

            TextView messageView = new(context)
            {
                Text = message,
            };
            layout.AddView(messageView, CreateLayoutParams(context, bottomMarginDp: 8));

            layout.AddView(CreateLabel(context, context.GetString(Resource.String.Name)), CreateLayoutParams(context, topMarginDp: 8));
            layout.AddView(nameEdit, CreateLayoutParams(context));

            layout.AddView(CreateLabel(context, context.GetString(Resource.String.poi_description_hint)), CreateLayoutParams(context, topMarginDp: 12));
            layout.AddView(descriptionEdit, CreateLayoutParams(context));

            layout.AddView(CreateLabel(context, context.GetString(Resource.String.poi_symbol_label)), CreateLayoutParams(context, topMarginDp: 12));
            layout.AddView(spinner, CreateLayoutParams(context));

            Android.Widget.ScrollView scrollView = new(context);
            scrollView.AddView(layout, new FrameLayout.LayoutParams(AViewGroup.LayoutParams.MatchParent, AViewGroup.LayoutParams.WrapContent));

            return scrollView;
        }

        private static TextView CreateLabel(Context context, string text)
        {
            TextView label = new(context)
            {
                Text = text,
            };
            label.SetTextSize(ComplexUnitType.Sp, 12);

            return label;
        }

        //A LayoutParams object can only be used for one view, so a new one is needed for each view
        private static LinearLayout.LayoutParams CreateLayoutParams(Context context, int topMarginDp = 0, int bottomMarginDp = 0)
        {
            return new LinearLayout.LayoutParams(AViewGroup.LayoutParams.MatchParent, AViewGroup.LayoutParams.WrapContent)
            {
                TopMargin = ToPixels(context, topMarginDp),
                BottomMargin = ToPixels(context, bottomMarginDp),
            };
        }

        private static int ToPixels(Context context, int dp)
        {
            return (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, dp, context.Resources!.DisplayMetrics);
        }

        /// <summary>
        /// The rows of the symbol dropdown: the icon and the name of the symbol. The closed and the open dropdown use the same rows.
        /// </summary>
        private sealed class PoiSymbolAdapter(Context context, IReadOnlyList<POISymbol> items) : BaseAdapter<POISymbol>
        {
            private const int IconSizeDp = 32;
            private const int IconRightMarginDp = 12;
            private const int RowPaddingDp = 8;

            //Decoded once per dialog, not on every GetView call. Several symbols can share an icon, e.g. RoundFlag
            private readonly Dictionary<string, Android.Graphics.Bitmap?> _bitmaps = new(StringComparer.Ordinal);

            public override POISymbol this[int position] => items[position];

            public override int Count => items.Count;

            public override long GetItemId(int position) => position;

            public override AView GetView(int position, AView? convertView, AViewGroup? parent)
            {
                return BuildRow(position, convertView);
            }

            public override AView GetDropDownView(int position, AView? convertView, AViewGroup? parent)
            {
                return BuildRow(position, convertView);
            }

            private AView BuildRow(int position, AView? convertView)
            {
                POISymbol item = items[position];

                //Reuse the row if Android hands one back and it is one of ours
                LinearLayout? row = convertView as LinearLayout;
                ImageView? icon = row?.GetChildAt(0) as ImageView;
                TextView? label = row?.GetChildAt(1) as TextView;

                if (row == null || icon == null || label == null)
                {
                    (row, icon, label) = CreateRow();
                }

                icon.SetImageBitmap(GetBitmap(item.Icon));
                label.Text = item.DisplayNameResourceId == 0 ? item.Symbol : context.GetString(item.DisplayNameResourceId);

                return row;
            }

            private (LinearLayout Row, ImageView Icon, TextView Label) CreateRow()
            {
                LinearLayout row = new(context)
                {
                    Orientation = Android.Widget.Orientation.Horizontal,
                };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(ToPixels(context, RowPaddingDp), ToPixels(context, RowPaddingDp), ToPixels(context, RowPaddingDp), ToPixels(context, RowPaddingDp));

                ImageView icon = new(context);
                icon.SetScaleType(ImageView.ScaleType.FitCenter);
                row.AddView(icon, new LinearLayout.LayoutParams(ToPixels(context, IconSizeDp), ToPixels(context, IconSizeDp))
                {
                    RightMargin = ToPixels(context, IconRightMarginDp),
                });

                TextView label = new(context);
                label.SetTextSize(ComplexUnitType.Sp, 16);
                row.AddView(label, new LinearLayout.LayoutParams(AViewGroup.LayoutParams.WrapContent, AViewGroup.LayoutParams.WrapContent));

                return (row, icon, label);
            }

            private Android.Graphics.Bitmap? GetBitmap(string resourceName)
            {
                if (_bitmaps.TryGetValue(resourceName, out Android.Graphics.Bitmap? cached))
                {
                    return cached;
                }

                Android.Graphics.Bitmap? bitmap = null;
                try
                {
                    using Stream? stream = typeof(PoiDialog).Assembly.GetManifestResourceStream(resourceName);
                    if (stream != null)
                    {
                        bitmap = Android.Graphics.BitmapFactory.DecodeStream(stream);
                    }
                    else
                    {
                        Serilog.Log.Warning("PoiDialog - Embedded resource '{ResourceName}' not found", resourceName);
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "PoiDialog - Failed to load '{ResourceName}'", resourceName);
                }

                _bitmaps[resourceName] = bitmap;
                return bitmap;
            }
        }
    }
}
