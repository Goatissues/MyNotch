---
name: ui-design
description: Detailed MyNotch UI/UX, glass overlay, layout, typography, animation, and DPI scaling rules. Load only when editing UI or styling.
---

# MyNotch UI Design

MyNotch uses native WPF for settings and a Win32/DirectComposition shell with SkiaSharp rendering for the overlay. Preserve the established visual language in the exact UI files being changed.

- Establish a clear hierarchy with a small number of emphasis levels. Reuse existing spacing and alignment patterns; keep related controls grouped and labels concise.
- Keep glass and translucent surfaces consistent with the existing theme and backdrop treatment. Preserve legibility over changing desktop content; avoid stacking opaque or competing effects.
- Use the existing typography, theme colors, and icon conventions. Maintain readable contrast in Windows 10/11 dark and light contexts, and align icons optically with text.
- Keep animations short, smooth, and interruptible. Avoid per-frame allocations, timers, or work while idle; maintain high frame rates without jank or unnecessary CPU/GPU use.
- Handle per-monitor DPI changes from 100% through 200% and beyond. Use device-independent layout where appropriate, refresh monitor bounds after changes, and avoid stale pixel measurements on mixed-DPI displays.
- Check hit testing, click-through margins, focus behavior, and topmost/activation rules. Ensure content does not clip or truncate at supported sizes, and provide clear hover, focus, pressed, disabled, and error states.

## Before finishing a UI edit
- Check spacing, alignment, contrast, icon placement, and text overflow at relevant window sizes.
- Check interaction states and hit targets, including transparent overlay edges where applicable.
- Check behavior on mixed-DPI monitors and during DPI or display changes.
- Keep animations lightweight and confirm idle behavior does not add recurring work.
