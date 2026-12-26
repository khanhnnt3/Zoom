namespace Zoom
{
    using GameHelper.Plugin;

    /// <summary>
    ///     Persisted plugin settings (saved to config/settings.txt).
    /// </summary>
    public sealed class ZoomSettings : IPSettings
    {
        /// <summary>
        ///     Maximum camera zoom-out distance (the game's clamp value).
        ///     Higher values let the camera zoom out further.
        /// </summary>
        public float ZoomValue { get; set; } = 30.0f;

        /// <summary>
        ///     When true, scrolling the mouse wheel no longer changes the camera zoom.
        /// </summary>
        public bool DisableMouseWheelZoom { get; set; }
    }
}