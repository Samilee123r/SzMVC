# SeizurePlayback - Video-EEG seizure reviewer

SzPlay is a Windows desktop application for lab technicians reviewing rodent EEG recordings. It displays multiple EEG channels from a BIOPAC `.acq` file alongside the corresponding animal videos. Click a trace to see what the animal was doing at that moment, then mark and classify an event to save its timing, EEG, and video together. Dr. Kyle E. Thomson developed the original application in 2015. Samantha L. Roberts developed the current version and added additional features in 2026.

## Open a Recording

1. Launch `SzPlay.exe`. In **Browse For Recording Day**, select the date-and-time folder for the session (for example, `20241209-124332`) and choose **Open Recording**.

2. In **File Review Status**, enter your initials and check **Reviewing** to track your progress. Check it each time you want to continue a tracked review. Leave it unchecked for a spot check. You can still capture and save events during a spot check.

3. Choose **Start From Beginning** or **Resume**. Resume uses the progress saved for that recording. When you close a tracked primary review, the application saves your position if it is further along than the previously saved progress in the recording’s settings.

The folder browser shows the review status for each recording day. Gray means there is no seizure summary file, red means a summary exists and progress is below 99%, and green means a summary exists and progress is at least 99%. Starting a tracked review creates the summary even if you find no events.

## Navigate the EEG and Video

With **Seizure Capture** off, click the EEG trace for the animal and time you want to inspect. **Video Review** switches to that channel and starts real-time playback at the selected second. For video playback, keep the camera files beside the `.acq` file with their original names. For example, `20241209-124332-000.acq` pairs with camera files such as `20241209-124332_000.mp4`. Use the timeline slider to move to another part of the recording.

| In the EEG window | Action |
| --- | --- |
| Down Arrow | Play or pause. |
| Up Arrow | Switch between real-time and fast playback. |
| Left / Right Arrow, in real time or while paused | Pause and place the current time at the right / left edge of the EEG window. Press the same arrow again to move a full window backward / forward. |
| Left / Right Arrow, while fast playback is running | Slow down / speed up the advance between EEG screens. |

### Set up the two monitors

The application is designed for two monitors. Choose **Screen Swap** in Video Review to exchange the two maximized windows. **Light Mode** or **Dark Mode** changes both windows together.

### Adjust the EEG display

| Control in Video Review | How to use it |
| --- | --- |
| **Window size** | Choose 30, 60, 90, 120, or 180 seconds of EEG per screen. A shorter window spreads the same event across more of the screen. |
| **Pause between screens** | Choose 2–5 seconds to set how long each screen stays visible during fast playback. |
| **Auto Zoom** | Click **Auto Zoom: Off** to turn it on. Each channel uses a scale calculated for the current recording hour. Moving to another hour applies that hour’s scale. Click **Auto Zoom: On** to turn it off and reset the scales. |
| **Zoom Controls** | Move **All** to scale all traces together, or move an individual channel’s slider to enlarge just that trace. Adjusting a slider turns off auto zoom. |
| **Signal Display** | Choose **Contained** to keep each trace in its row. Switch to **Overlap** to let enlarged traces extend into neighboring rows. |
| **EEG Channel Visibility** | Check or uncheck a channel to show or hide it in the EEG plot and Fast Detection list. Channels labeled `E` start hidden. |
| **EEG FIR Filters** | Toggle filtering for the EEG and detection traces. The filters include a 60 Hz notch for line noise. |

### View a channel’s spectrogram

In the EEG window, choose **Show Spectrogram**, then click the channel you want to examine. Its row expands to show a color map above the EEG trace. Read time from left to right and frequency from bottom to top. Warmer colors indicate stronger signal power. The map covers the current EEG window. Use **Window size** or move along the timeline to examine a different interval. Choose **Hide Spectrogram** to return to the regular trace, or **Cancel Spectrogram Choice** if you have yet to pick a channel.

Use **Hotkey Help** in the video window to see the navigation shortcuts. Choose **Open New File** and confirm to return to the recording browser when you are ready to switch sessions.

## Mark and Save an Event

1. In the EEG window, turn **Seizure Capture** on. On one animal’s trace, press at the event onset, drag to the end, and release.

2. In **Seizure Details**, review the video, which starts at the selected onset. Choose **Non-Seizure**, **1** through **5**, or **Popcorn**. Add any observations under **General Notes**, then choose **Save**. Capture turns off after saving. Turn it on again for the next event.

3. Open **Saved Seizures** and double-click a row to revisit its EEG and video. **Delete Selected** permanently removes the selected summary entries and their associated export files after confirmation.

A primary review writes events to `Seizure/<recording>.txt` beside the `.acq` file and exports a `.dat` EEG snippet and an `.mp4` video clip for each event when possible. The summary entry is written first, so an event can appear in **Saved Seizures** even if a clip export fails. If you need a clip, check the `Seizure` folder before repeating the capture.

## Review Fast Detection Candidates

If a matching `.det` file is present beside the `.acq` file, choose **Fast Detection** in the video window. Use **Back Page** and **Forward Page** to scan the visible channels. Click a candidate row to select it, or click it again to deselect it. Choose **Review Selected** to inspect the candidates on the normal EEG plot with video.

Use **Back Candidate** and **Forward Candidate** to move through the selection. To record an event, use **Seizure Capture** and save the interval you observed. The counter shows your position among the remaining potential seizures. For example, `2/5` means you are viewing the second of five candidates. Saving it as a true seizure removes it from the candidate list, so the total drops to four. It is still available under **Saved Seizures**. Moving to another candidate without saving leaves the total unchanged. In a tracked review, the application can mark the recording complete when you reach the last detection page with no selections or have opened every candidate in the selected group.

## Perform a Secondary Review

In **File Review Status**, enter initials different from the primary reviewer’s and choose **Secondary Review**. The recording opens at the beginning with the primary markings hidden. Mark events as usual. Finish this pass before closing the recording. Closing early discards the secondary markings held in memory. At completion, `Seizure/<recording>_disc.txt` lists events found by only one reviewer, with that reviewer’s initials.

## Run from Source

The `SzPlay` repository contains a C# WPF application built with the Model–View–ViewModel (MVVM) pattern. On Windows with the .NET 10 SDK installed, run the following from the repository root.

```powershell
dotnet run --project .\SzPlay\SzPlay.csproj
```

The project uses LibVLCSharp for video playback and includes FFmpeg and ffprobe for working with video files.
