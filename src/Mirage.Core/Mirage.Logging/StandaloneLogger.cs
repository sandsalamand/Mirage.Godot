using System;

namespace Mirage.Logging
{
    public class StandaloneLogger : ILogger
    {
        public ILogHandler logHandler { get; set; }
        public bool logEnabled { get; set; }
        public LogType filterLogType { get; set; }

        public StandaloneLogger(ILogHandler logHandler = null)
        {
            // set initial log handler to be itself
            this.logHandler = logHandler ?? this;
            filterLogType = LogType.Log;
            logEnabled = true;
        }

        public bool IsLogTypeAllowed(LogType logType)
        {
            if (!logEnabled) { return false; }
            if (logType == LogType.Exception) { return true; }
            if (filterLogType == LogType.Exception) { return false; }

            // if check type is less than logger type
            // eg check error <= warning === true
            return logType <= filterLogType;
        }

        public void Log(LogType type, object message)
        {
            if (IsLogTypeAllowed(type))
                logHandler.LogFormat(type, message.ToString());
        }

        public void Log(object message)
        {
            if (IsLogTypeAllowed(LogType.Log))
                logHandler.LogFormat(LogType.Log, message.ToString());
        }

        public void LogWarning(object message)
        {
            if (IsLogTypeAllowed(LogType.Warning))
                logHandler.LogFormat(LogType.Warning, message.ToString());
        }

        public void LogError(object message)
        {
            if (IsLogTypeAllowed(LogType.Error))
                logHandler.LogFormat(LogType.Error, message.ToString());
        }

        public void LogException(Exception ex)
        {
            if (IsLogTypeAllowed(LogType.Exception))
                logHandler.LogException(ex);
        }

        #region Implementation of ILogHandler
        private ConsoleColor[] logTypeToColor = new ConsoleColor[] {
            ConsoleColor.Red,
            ConsoleColor.Red,
            ConsoleColor.Yellow,
            ConsoleColor.White,
            ConsoleColor.Red,
        };


        /// <summary>
        /// Browsers (and WASI) have no console colours: setting one throws PlatformNotSupportedException, which would turn
        /// every log line into an exception (and an exception thrown while logging an exception into a new one each tick).
        /// </summary>
        private static readonly bool s_consoleHasColors = !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi();

        public void LogFormat(LogType logType, string format, params object[] args)
        {
            if (IsLogTypeAllowed(logType))
            {
                // only use format if there are args
                var msg = (args != null && args.Length > 0)
                    ? string.Format(format, args)
                    : format;

                WriteLine(logType, msg);
            }
        }

        void ILogHandler.LogException(Exception exception)
        {
            if (logEnabled)
                WriteLine(LogType.Exception, exception);
        }

        private void WriteLine(LogType logType, object line)
        {
            if (!s_consoleHasColors)
            {
                Console.WriteLine(line);
                return;
            }

            Console.ForegroundColor = logTypeToColor[(int)logType];
            Console.WriteLine(line);
            Console.ResetColor();
        }

        #endregion
    }

    public static class Debug
    {
        public static ILogger unityLogger { get; set; } = LogFactory.GetLogger(typeof(Debug));

        public static void Assert(bool condition)
        {
            if (!condition) unityLogger.LogError("Assertion failed");
        }
        public static void Assert(bool condition, string message)
        {
            if (!condition) unityLogger.LogError(message);
        }
        public static void Log(string message) => unityLogger.Log(message);
        public static void LogWarning(string message) => unityLogger.LogWarning(message);
        public static void LogError(string message) => unityLogger.LogError(message);
        public static void LogException(Exception e) => unityLogger.LogException(e);
    }
    // enum to match unity
    public enum LogType
    {
        Error = 0,
        Assert = 1,
        Warning = 2,
        Log = 3,
        Exception = 4,
    }

    // Interface to match unity
    public interface ILogHandler
    {
        void LogFormat(LogType logType, string format, params object[] args);

        void LogException(Exception exception);
    }

    // Interface to match unity
    public interface ILogger : ILogHandler
    {
        LogType filterLogType { get; set; }
        ILogHandler logHandler { get; set; }
        bool logEnabled { get; set; }

        bool IsLogTypeAllowed(LogType logType);
        void Log(LogType type, object message);

        void Log(object message);
        void LogWarning(object message);
        void LogError(object message);
    }
}

