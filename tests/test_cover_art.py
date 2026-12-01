import unittest

import ytmusic_downloader as engine


class CoverArtUrlTests(unittest.TestCase):
    def test_album_art_requests_uploaded_original_first(self):
        url = "https://yt3.googleusercontent.com/ABC-def_123=w120-h120-s-l90-rj"
        self.assertEqual(engine.thumbnail_url_candidates(url), [
            "https://yt3.googleusercontent.com/ABC-def_123=s0",
            url,
        ])

    def test_lh3_album_art_without_size_suffix(self):
        url = "https://lh3.googleusercontent.com/XYZ"
        self.assertEqual(engine.thumbnail_url_candidates(url)[0], "https://lh3.googleusercontent.com/XYZ=s0")

    def test_video_thumbnail_prefers_maxres_then_smaller_sources(self):
        url = "https://i.ytimg.com/vi/CSo0rfnWUQM/hqdefault.jpg?sqp=-oaymwEW&rs=AMzJL3n"
        self.assertEqual(engine.thumbnail_url_candidates(url), [
            "https://i.ytimg.com/vi/CSo0rfnWUQM/maxresdefault.jpg",
            "https://i.ytimg.com/vi/CSo0rfnWUQM/sddefault.jpg",
            "https://i.ytimg.com/vi/CSo0rfnWUQM/hqdefault.jpg",
            url,
        ])

    def test_webp_video_thumbnail_uses_jpeg_source(self):
        url = "https://i9.ytimg.com/vi_webp/abc/mqdefault.webp"
        self.assertEqual(engine.thumbnail_url_candidates(url)[0], "https://i9.ytimg.com/vi/abc/maxresdefault.jpg")

    def test_unknown_host_and_missing_url(self):
        self.assertEqual(engine.thumbnail_url_candidates("https://example.com/a.jpg"), ["https://example.com/a.jpg"])
        self.assertEqual(engine.thumbnail_url_candidates(None), [])


if __name__ == "__main__":
    unittest.main()
