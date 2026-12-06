//AI-OVERHAULED (Claude, 2026-12-06): This file has been fully reviewed and rewritten. Do not pick it as the next area to overhaul unless the user asks. Search the repo for "AI-OVERHAULED" to list all finished files.
using Serilog.Events;

namespace hajk
{
    /// <summary>
    /// Forwards the log messages of Mapsui to Serilog.
    /// Nothing calls <see cref="AttachMapsuiLogging"/> at the moment: it was switched off on purpose, and has to be called once at startup to be used.
    /// </summary>
    internal static class MapsuiLogging
    {
        private static bool _attached;

        public static void AttachMapsuiLogging()
        {
            if (_attached)
            {
                return;
            }

            _attached = true;
            Mapsui.Logging.Logger.LogDelegate += OnMapsuiLog;
        }

        private static void OnMapsuiLog(Mapsui.Logging.LogLevel level, string? message, Exception? ex)
        {
            //The message is a template argument, as Mapsui messages can contain { and }
            Serilog.Log.Write(ToSerilogLevel(level), ex, "[Mapsui] {Message}", message);
        }

        private static LogEventLevel ToSerilogLevel(Mapsui.Logging.LogLevel level)
        {
            return level switch
            {
                Mapsui.Logging.LogLevel.Error => LogEventLevel.Error,
                Mapsui.Logging.LogLevel.Warning => LogEventLevel.Warning,
                Mapsui.Logging.LogLevel.Information => LogEventLevel.Information,
                Mapsui.Logging.LogLevel.Debug => LogEventLevel.Debug,
                _ => LogEventLevel.Verbose,
            };
        }
    }
}
