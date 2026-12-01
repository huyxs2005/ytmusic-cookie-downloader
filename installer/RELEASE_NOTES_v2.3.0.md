# YouTube Music Downloader v2.3.0

- **Update from inside the app.** The sidebar now shows the app version and a **Check for updates** button. The app also checks when it opens. Updating downloads the new release, verifies its checksum, swaps it in and reopens the app. Cookies and playlist folders are kept, and a failed update restores the previous version.
- **Automatic engine updates.** When yt-dlp publishes a new release, GitHub Actions pins it, runs every test, builds the app and publishes a new release on its own, usually within 6 hours. YouTube changes like the one that broke v2.2.7 are fixed without anyone touching the code.
- **Sharper cover art in Poweramp and other players.** Album artwork is now embedded at its original resolution (typically 1400×1400) instead of a 1008px copy. Songs that use a video thumbnail get the 1280×720 frame instead of 480×360 with black bars.
- **Windows notification when a download finishes**, summarizing how many songs downloaded or failed. The taskbar button also flashes if the app is in the background.

Songs downloaded with earlier versions keep their existing cover art; newly downloaded songs get the sharper artwork.
