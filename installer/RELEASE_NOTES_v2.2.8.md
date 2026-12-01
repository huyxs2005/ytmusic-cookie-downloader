# YouTube Music Downloader v2.2.8

- **Downloads work again.** YouTube changed the JavaScript challenge it uses to protect audio links. The yt-dlp 2026.10.26 engine in v2.2.7 could no longer solve it with any runtime (Deno, Node or the bundled QuickJS), so YouTube returned only thumbnails and every song failed with "Requested format is not available". The engine now uses yt-dlp 2026.11.23, which solves the new challenge.

If songs failed in v2.2.7, open the playlist in v2.2.8 and choose **Retry failed**. Already-downloaded songs, manifests and M3U8 files are unchanged.
