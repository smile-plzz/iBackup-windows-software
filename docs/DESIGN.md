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
- Build settings from SettingRow, with a short title, one line of explanation, and search keywords.
- Changes made in Settings apply at once. Say so when something applies later.
- Explain unavailable features rather than displaying settings that silently do nothing.

Release checks should cover disconnected and connected states, waiting/scanning/copying/error states, narrow windows, light/dark themes, both densities, a custom accent, keyboard navigation, long paths, and populated history. A successful XAML build alone does not establish visual correctness.
