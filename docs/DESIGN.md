# Interface conventions

iBackup borrows the restraint of Apple interfaces without imitating macOS controls. It remains a native Windows app.

- Use system typography, with one page title and short supporting text.
- Keep content within an 880-pixel reading column (Library uses the full width); constrain the scroll viewport so narrow windows cannot clip the controls.
- Use the shared styles in Themes/Controls.xaml: 12-pixel card radii, density-aware spacing, and theme-aware neutral surfaces on a Mica window.
- Reserve the accent color for the primary action and selected navigation. Status must also have a text label.
- Show Back up now whenever a device is ready. Show pause and cancellation controls only during an active backup.
- Keep progress, copied bytes, and file counts visible together. Do not use percentages to imply a scan has a known total.
- Use native controls and focus indicators. Give path selection and progress explicit accessible names.
- Adapt navigation to a compact rail when space is limited. Long descriptions and status messages must wrap.
- Put the body of a scrolling page in a Grid inside its ScrollViewer. A StackPanel with a maximum width directly in a ScrollViewer is centered by the width of its text and gets clipped.
- Build settings from SettingRow, with a short title, one line of explanation, and search keywords.
- Changes made in Settings apply at once. Say so when something applies later.
- Explain unavailable features rather than displaying settings that silently do nothing.

## Navigation

- The order is Home, Library, Transfer, History, and Settings in the footer. Ctrl+1 to Ctrl+5 follow it.
- Transfer holds both Wi-Fi directions behind one switch, "iPhone to PC" and "PC to iPhone". They share one on/off control and one card with the code, address, and PIN, which shows the code for the chosen direction. The direction is remembered while the app runs.
- A page opened on top (Choose what to copy, a session, Review duplicates, the safe to delete report) keeps the item it was opened from selected, and is left with Back, Alt+Left, or the mouse back button. Choosing the selected item again returns to its top page. Back is always visible and disabled when there is nothing to go back to, so the items do not move.
- Library keeps its filters and scroll position. Other pages start fresh.
- Leaving a page never stops work silently. A backup, Wi-Fi transfer, and the second copy continue, and Home or Transfer shows them. A page whose own work would stop asks first.
- Files can be dropped anywhere, except in the first-run guide and while a dialog is open. The whole window says what will happen, and the files are added in Transfer. Pages do not handle drops themselves.
- Home has one accented action: Back up now when a device is ready. Otherwise the text says how to connect one. Sending to the iPhone stays a quiet link.
- Say plainly when nothing was copied because everything is already backed up. Do not say it when copies cannot be reached.

## Wording

Use "iPhone", "PC", and "backup folder". The Wi-Fi feature is "Wi-Fi transfer". A button that copies files again says which files.

Release checks should cover disconnected and connected states, waiting/scanning/copying/error states, the drop hint, both Transfer directions, narrow windows, light/dark themes, both densities, a custom accent, keyboard navigation, long paths, and populated history. A successful XAML build alone does not establish visual correctness.
