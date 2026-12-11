// Copyright © 2017-2026 QL-Win Contributors
//
// This file is part of QuickLook program.
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

namespace QuickLook.Plugin.VideoViewer;

public partial class ViewerPanel
{
    /// <summary>
    /// Intentionally empty. The mpv backend renders into its own HWND; the old
    /// GlassLayer chain (VisualBrush + two blur passes) sat above the video and
    /// was a source of trailing on 10-bit 50fps clips. Kept as a partial hook so
    /// the legacy implementation can be restored from backup if needed.
    /// </summary>
    private partial void LoadAndInsertGlassLayer()
    {
    }
}
