# User guide

[Project overview](../README.en.md) · [Quick start](quick-start.en.md) · [简体中文](使用说明.md)

## Connections and protocols

Choose serial or TCP and enter the connection parameters. If the device requires a start-sampling command, send it from the command panel after connecting.

The protocol defines how bytes become readings and what each channel means. Configure delimiters and field mappings for ASCII (lines split on LF/CRLF by default; for CR-only devices set `AsciiLineEnding` in the protocol JSON; an empty mapped column between commas, or between tabs when the delimiter is a tab, rejects that line and reports the column number, while runs of spaces still count as one separator), or frame structure, data types, byte order, scaling, and checksums for binary data. Confirm channel order, names, and units against device output, then save the configuration or export it as JSON.

The two "磁梯度数采卡-pt" (ZDZ_C08) presets have a CRC field in the frame that the firmware does not compute yet, so their checksum segment is disabled by default and the presets connect as selected; once the firmware computes the CRC, tick "Enable checksum" in the checksum segment. The CCT-5 preset accepts only ADC frames with type A1 and length 24. Protocols you saved from the older preset are not changed: load the built-in preset again, or tick "参与帧同步校验" (check fixed value) on the "类型(A1)" and "长度(24)" segments. For binary protocols, unrecognized bytes between an accepted frame and the next header count as one error, plus one more for every two frame lengths (at least 1,024 bytes) in the same run, so the count keeps rising if the baud rate or protocol changes mid-stream; the remainder of a rejected frame is not counted again, and a partial frame received right after connecting is not counted. Importing or connecting with an unknown data type or other enum value in the protocol JSON is refused with the field location. See [protocol checksums and channel units](协议校验与单位.md) (Chinese) for setup, older protocol JSON files, variable-length segments, and preset units.

The nominal sampling rate is session metadata. It neither sends a command nor proves the device's actual output rate. The plot refresh rate controls how often the plot updates while new data arrives. The plot is not redrawn when there is no new data and no setting has changed, or while it is not visible (another page is open or the window is minimized). It shows the latest data as soon as you return, and saving is not affected. While the plot is not visible, channel readings and statistics update at most five times per second. The traffic log does not scroll while hidden and shows the latest 500 entries as soon as it is visible again. With "暂停滚动" (Pause scrolling) checked, the traffic log list stays unchanged and shows how many entries arrived during the pause; new entries are still kept in the background as the latest 500. Copy then copies the rows shown, Clear empties both the list and the background entries, and unchecking refreshes once to the latest 500 entries and follows the bottom. The acquisition and command pages share this state. Historical replay follows reading timestamps and the selected playback speed.

## Recording, replay, and export

A session is prepared before connecting, and valid readings are saved automatically. An original reading is the channel value after protocol parsing and before correction, including protocol-defined scaling or unit conversion. The raw-byte viewer supports communication debugging; the database stores readings rather than the entire wire byte stream.

Pausing plots, collapsing panels, display filtering, and display downsampling keep original-data recording active. Charts retain the latest 100,000 points per channel for display and interval analysis. The complete session consists of records committed to SQLite. The display point limit (显示点数上限) is 0 for no limit, or at least 2; any other value is reverted to the previous setting.

Interval statistics and Export this span (导出这一段) use the same raw readings, names, and units, captured when the interval is selected. Reconnecting, starting replay, or continuing to capture does not change them. When the plot switches to new data the tab says so; select again to use the current plot. While the display is paused, the selection uses the frozen data on screen.

Formula channels support `+ - * /`, `sqrt`, `abs`, `pow`, and parentheses. A minus sign can precede a number, channel, parenthesis, or function and binds tighter than multiplication and division, for example `2*-CH0`. `^` is not supported; use `pow`: `-pow(CH0,2)` squares first and then negates, `pow(-CH0,2)` negates first.

The channel display order set in the Channels tab (通道) is saved and restored the next time you connect with the same number of channels; if the number changes, the protocol's order is used. The order affects display only, not saved or exported data.

When another program such as antivirus, backup, or a database viewer holds the database, capture continues and readings wait in memory in order. The Save (保存) stage at the top shows "数据库正忙，正在等待保存" (database busy, waiting to save) and the number of pending readings. Once the database is free, everything is written and the message disappears. The wait is limited to 60 seconds, or to about 128 MB of pending readings if that is reached first; after that it is handled as a storage failure. If you stop capture or close the application during the wait and the data still cannot be written within about 5 to 6 seconds, you are asked to finish saving first; once the database is free, choose Retry write (重试写入) if a storage failure is shown, then close again. While a stopped session is not fully saved, the top left shows "已停止，保存未完成" (stopped, not fully saved); "连接中断" (connection interrupted) is shown only when the device disconnects unexpectedly.

Changes to the plot refresh rate and update settings made meanwhile take effect immediately; if they cannot be written, the settings page says so next to each setting. After the database is free, they are saved automatically the next time readings or another setting are written, or when you exit at the latest, and the message disappears. If a new session name or note is not saved, a message explains why; edit it again once the database is free. If you stop and the data is only saved later with Retry write (重试写入), the session's end time is still the time it stopped accepting readings.

A storage failure stops accepting new measurements and disconnects. Accepted pending batches remain in memory. Fix the cause and choose Retry write (重试写入) to finish the old session before reconnecting. The pending queue is not a durable recovery log: power loss or forced termination can lose uncommitted data. Normal disconnect and shutdown wait for storage to finish.

Select a session in data management to query, replay, or export CSV. Replay supports pause, seek, and speed control, and is disabled while a live connection exists. After disconnecting, replay becomes available once the previous capture has been saved; if saving failed, choose Retry write (重试写入) first. Replay is ordered and timed by actual elapsed time, so daylight-saving changes do not affect it; the display uses local time. Export options include time ranges, channels, precision, original values, and saved correction results. Start and end times form an exact closed interval, and queries and exports select the same records.

The time range on the Analysis page is in seconds from the session start; an empty end is unlimited. When the device clock differs from the computer clock, leave both ends empty to read every reading. Analysis reads in the background and can be cancelled at any time. Very old versions may have stored only processed values: analysis states how many readings lack original values, and orthogonality fitting does not accept sessions containing them.

Before deleting a session, the confirmation shows the number of readings actually stored in the database. A session being recorded cannot be deleted, including one recorded by another window of the program; if the application cannot tell, it treats the session as being recorded. A session left behind by a crash is reported as not properly ended (没有正常结束): agree to recover it first (the count is checked and an end time is added; readings are not changed), then confirm the deletion. Versions before v0.6.22 do not register that they are recording, so make sure no older version is recording before deleting such a session, and do not use one database with old and new versions at the same time.

The reading count in the session list is written when a session ends normally. A session that did not end properly shows 未正常结束 and one being recorded shows 采集中; neither means that it is empty. Choosing Delete first shows the number of readings actually stored, and nothing is deleted before you confirm.

Large sessions are deleted in batches, so recording and saving continue meanwhile. A very large session takes from tens of seconds to a few minutes; the number of rows deleted so far is shown above the session list (corrected results are deleted first). You can keep working, but that session cannot be replayed, exported, or changed, and another session cannot be deleted at the same time. If deletion fails, or the application exits or loses power part-way, the session name and count are marked 删除未完成 (deletion unfinished). Its remaining data is incomplete: it cannot be replayed, analysed, used for fitting, exported, corrected, renamed, or given new notes, and the session details explain why. The export and correction options and channel checkboxes are disabled; only Delete remains available. Choose Delete again to continue from where it stopped.

A separate device-storage download workflow is not implemented. The ZDZ Read Stored Data preset cannot be sent; custom commands and free HEX transmission also lack download isolation. CSV export of locally saved sessions remains available. See [device-storage download boundaries](协议校验与单位.md#设备存储下载边界) (Chinese).

## Commands and responses

Select a protocol-associated command, enter its parameters, and send it, or use free ASCII/HEX transmission. Check the required terminators, byte order, and checksum. Parameters are checked against the command definition (type, options, range, finite value) before anything is written; the preview and send result name the parameter and its allowed range. Parameters without a declared range are checked only for type and finiteness. Free transmission is not checked.

Custom command groups are stored in the database. If they cannot be read, the Commands page explains why and disables adding, importing, and exporting so that saved commands are not overwritten; click "重新读取" (Reload) to try again. If two program windows both change custom commands, the one that saves later merges both sets of changes and says so on the Commands page. When both changed the same group, this window's version is kept as a separate group whose name ends in （本窗口） (this window); check both and delete the one you do not need. v0.6.30 and earlier do not check before saving and still overwrite the other window's changes, so do not edit commands in old and new versions at the same time.

Written status confirms a local connection write. A matching-response status confirms receipt of a message satisfying the configured criteria. Device execution still depends on the protocol's meaning or observed behavior. Sends are serialized until a response, timeout, or disconnect cancellation. Free sends without response criteria wait for timeout or cancellation. Protocols without request IDs can still misattribute an ACK that arrives after a timeout.

## Data correction

Orthogonality correction is optional; ordinary capture does not require correction profiles. Applying correction preserves original values. Historical batch correction can save separate results. When stored readings already contain processed values, batch correction and playback recompute from the linked original values. If only processed values exist, the application reports that the originals are missing and refuses to correct them, so offsets are never subtracted twice.

The offset/gain page currently only stores and manages per-channel offset and gain parameters. Capture, chart display, playback and export never apply them.

An orthogonality profile's fitting unit must match the target channels. `uT`, `µT`, and `μT` are equivalent, but offsets are not converted automatically. Older profiles without recorded units remain unknown and require refitting or an explicitly unit-tagged import.

Live collection, manual 48-point collection, and saved sessions take fitting samples from the channels chosen under Fitting channels in step 2 of the wizard: one channel each for X/Y/Z for a single triaxial sensor, or one set per probe for a dual triaxial setup. The application suggests channels from their names (for example X1/Y1/Z1 or Bx/By/Bz), and you can change them; temperature, gradient, and other channels do not take part in the fit. The selected channels must be distinct and share the same explicit magnetic unit (nT/uT/mT/T). File import takes a CSV/TXT file with three columns (six for dual triaxial) and requires choosing the value unit. Ordinary capture, plotting, and correction with explicit channel mappings are unaffected by the fitting-channel selection.

When importing a file:

- A CSV exported from the Data page with default options (header such as `Timestamp,X [nT],Y [nT],Z [nT]`) can be imported directly. Units in the header must match the selected value unit. The file is rejected, and nothing is converted, if they differ, if the axes use different units, or if the unit is not magnetic.
- Empty fields keep their column position. A row missing any required axis (empty, unparseable, NaN, or infinite) is skipped, and the status lists the first few row and column numbers. Temperature or the other probe's columns never fill the gap. For dual triaxial files, a row that lacks only the second group still contributes to the first group, and the status says which rows the second group is missing.
- Use `.` as the decimal separator. A semicolon- or tab-separated file, with or without a header, may also use decimal commas, for example `1,5;2,5;3,5`. If the role of the comma cannot be determined (for example `1,234;2,345;3,456` could use thousands separators, or one file mixes both styles), nothing is guessed: a file without a header is rejected, and in a file with a header the rows containing commas are skipped, with an explanation. Use `.` instead.
- The raw record saved automatically during calibration collection (`*_raw.csv`) cannot be imported. Skips, re-recordings, undo, and clear exist only as `#` comments, so discarded points are still present as data rows. Load the same collection from Saved sessions, or export that session from the Data page and import the export.

The optional reference field uses the unit of the fitting data. A value entered before the unit is known is cleared when the unit is first determined, and a message shows the previous value so you can re-enter it in the new unit. Changing the unit does the same. Loading another batch in the same unit keeps the value. Leave it empty to estimate it from the samples.

Points whose total field deviates from the mean by more than three standard deviations are rejected first. A manual 48-point batch then needs at least 43 valid samples; continuous collection, file import, and saved sessions need at least 100. The two probes of a dual triaxial setup are counted separately. When there are too few, the message gives the current valid count, the required count, how many are missing, and how many were rejected. For manual collection, record all 48 stable orientations and spread them as evenly as possible. If some direction is more than 60° from the nearest sample, the application warns that orientation coverage is insufficient and names the missing side in the sensor frame (for example -Z). The warning does not block the calculation, and it cannot reliably detect that a single face was skipped; use the list of unfinished faces above the grid for that.

Manual 48-point collection follows a fixed sequence of 6 faces × 8 headings. Each grid row is a face and each column a heading (clockwise seen from above, 45° apart; no need to align with north):

| Points | Pose | Part that points along the heading |
| --- | --- | --- |
| 1–8 | Upright, head up | Side mark |
| 9–16 | Upright, head down | Side mark |
| 17–24 | Lying, side mark up | Head |
| 25–32 | Lying, side mark to the right (looking along the head) | Head |
| 33–40 | Lying, side mark down | Head |
| 41–48 | Lying, side mark to the left (looking along the head) | Head |

1. Mark one end of the probe as the head (头) and one side as the side mark (侧) with paper tape, not magnetic labels. For a single triaxial sensor choose the cube or cylinder shape; a dual triaxial setup shows the gradiometer rod.
2. For turning hints, set which sensor axis and sign the head and the side mark point along, and confirm whether the sensor frame is right-handed (default) or left-handed. For dual triaxial setups, enter the axes of the first group (probe 1). Single and dual settings are saved separately. Without these settings only the drawing is shown. If the turning hint is reversed, check the handedness.
3. Place the probe as drawn. The first point of each face can use any heading; after that follow the "turn clockwise / counterclockwise by about N°" hint, hold still until the application says the point can be recorded, then click Record current point. Each point uses only the 10 new readings received since the last record or point change.
4. You can skip a point or click any cell to do another one first. Recording a cell that already has a sample replaces it; Undo also reverts a replacement. Once all 48 points exist, nothing more is appended.

The hints are advisory. Hand tilt affects the angle, more so at steep magnetic dip, and you can always record manually. When the dip is too steep (above roughly 70°), readings stop, or values are invalid, only the drawing is shown together with the reason. A possible pose mismatch means only that the readings do not fit the current face; the application does not identify the actual face. For dual triaxial setups, turn about the middle of the rod and keep the whole area swept by both ends magnetically uniform and free of iron.

If the device disconnects during collection, recorded points are kept and readings buffered before the disconnect are discarded. After reconnecting with the same channel layout you can continue, again with 10 new readings per point. A different layout stops the fitting collection. When switching to another device, stop and start a new batch instead of mixing points from two devices in one fit.

If a whole face was never recorded, the status names it when collection stops.

Once live collection starts, step 2 shows the raw data file below the collection controls: its file name, folder (by default `%LocalAppData%\MagnetometerSystem\statistics\calibration_raw`), and the number of rows written, with Open file and Open containing folder buttons. The file is append-only; undo, clear, re-recording, and out-of-order points in manual mode add `#` comment lines (row numbers follow the order of writing, not the point number). Disconnects and reconnects also add a comment line with the serial port or TCP address, so rows can be traced to a connection. The most recent file stays visible after collection stops. If the file cannot be created or a write fails, the reason appears there while collection continues and the fitting samples are unaffected.

Historical batch corrections are saved as separate versions. Their identifiers include both profile IDs, channel mappings, fitting units, and a calculation-parameter fingerprint. Editing parameters under the same profile ID preserves previous results. Select a saved correction version when exporting; the CSV `CorrectionVersion` column records its full identifier. Legacy single-profile results remain selectable and exportable.

Correction results are written in small batches and can be generated while recording. A version is listed only after all of it is written; if generation fails or the program exits midway, existing versions are unaffected and you can simply generate again. Only one window of the program can save correction results to a database at a time.

## Data locations and upgrades

- Default database: `data\magnetometer.db` in the program folder (installed and portable alike), falling back to `%LOCALAPPDATA%\MagnetometerSystem\magnetometer.db` if that folder is not writable (once `data` holds a database there is no fallback; a write failure is reported instead of opening the old copy). Settings shows the path in use.
- Upgrading from a version before v0.6.16: on first start the old `%LOCALAPPDATA%\MagnetometerSystem\magnetometer.db` is copied into `data`; the old file stays, with a note left beside it. If copying fails, the old database is used for that run and copying is retried next start. Migration happens once; deleting the database in `data` afterwards does not trigger another copy. If other windows of the program (including older versions) are open at startup, the old database is used for that run and migration waits until all are closed.
- After migration, do not run versions before v0.6.16 (for example a kept old portable package): they still write `%LOCALAPPDATA%\MagnetometerSystem\magnetometer.db`, and that data will not appear in the new version.
- To upgrade the portable version, extract over its folder; if you extract to a new folder, copy the old `data` folder across.
- The `magnetometer.db.locks` folder beside the database identifies sessions being recorded. Do not delete it while the program is running; it does not need to be copied when backing up or moving the database.
- The first start after upgrading may show that the database index is being upgraded (正在升级数据库索引), which can take a while with many saved correction results. If other windows of the program are open, this is postponed to a later start.
- Logs: the application directory's `logs` folder, falling back to `%LOCALAPPDATA%\MagnetometerSystem\logs` if necessary.
- Close the application and back up the database before upgrading or migrating. Legacy fixed-column records remain in `readings_legacy_*` / `corrected_readings_legacy_*`. Their sessions report that migration is required; they are not automatically converted for replay or export.
- The development version supports Automatic, Gitee and GitHub update sources in Settings → Software updates; the preference is saved immediately. Automatic mode compares stable versions, prefers complete assets for the same version, and uses Gitee when both are complete. A network download failure can switch to a mirror of the same version and package kind, using that mirror's own checksum manifest. Missing/invalid checksums, hash mismatch and user cancellation do not trigger fallback.
- The update dialog shows the download platform and offers manual selection when both platforms have the same version. Downloads are restarted and validated independently; an older mirror is never substituted.
- Published V0.5.0 checks Gitee only. Manual downloads remain available. See the [release procedure](发布流程.md) (Chinese) for packaging and publication.

## Troubleshooting

| Symptom | Check |
| --- | --- |
| Connected, but no data | Whether the device streams automatically, connection parameters, required start command |
| Bytes arrive, but no readings | Line endings, delimiters, frame length, byte order, checksum range, field mappings |
| Wrong plotted channels or values | Channel indices, units, scaling, display offsets, calculated-channel sources |
| Plots update, but storage fails | Storage errors, pending writes, database-directory permissions; plotting does not prove a committed transaction |
| Written command has no effect | Bytes received by the peer, terminators, checksum, response criteria, device execution conditions |

Include the application version, reproduction steps, connection parameters, protocol JSON, minimal incoming/outgoing frames, and relevant logs when reporting an issue. See [testing and acceptance](testing-and-acceptance.md) (Chinese) for test coverage and device-validation records.

## Feedback (development builds)

Open Feedback from the main window status bar or About dialog. Enter the usage scenario and problem or feature description. Name and contact are optional and visible only to the maintainer. No account or login is needed. The window leaves acquisition controls available, saves a local draft, and preserves the submission ID for retries. "Attach program logs from the last 3 days" is checked by default; "View log content" shows what will be sent: submissions and retries send exactly that snapshot, without later log entries, until you click "刷新日志" (Refresh logs). The line above the submit button states when that snapshot was read and warns when it was saved by an earlier window; refresh it before reporting a new problem. Logs have the Windows user name and computer name removed and are stored only on the feedback server for the maintainer, never published. The deployed service has been authorized, and automatic GitHub Issue creation has been verified; the maintainer decides whether to act on each submission. Published V0.5.0 packages do not yet include this feature.
