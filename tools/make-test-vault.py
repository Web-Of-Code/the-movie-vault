"""Builds a throwaway vault with real, tiny video files for testing the app (no real movies needed).

    python tools/make-test-vault.py <vault folder>

Everything is generated with ffmpeg: test patterns labelled with the title and a running clock, sine-tone audio.
  Films/Logan (2017).mkv           40 s, English + Spanish audio, English + Spanish subtitles
  Films/X-Men Apocalypse (2016)    DTS audio (Windows can't decode it: tests the warning)
  other films                      20 s, one AAC track
  Series/X-Men '97/Season 01       E01-E10, ~55 s each: a cold open of its own, the same 30 s theme, its own ending
                                   (tests intro detection, Skip intro, up-next and auto-advance)
Plus clearly fake "TEST" artwork and metadata for Logan and X-Men '97, and some watch progress.
The folder is deleted first if it exists.
"""

import json
import os
import shutil
import sqlite3
import subprocess
import sys
import time

from PIL import Image, ImageDraw, ImageFont

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FONT = "C\\:/Windows/Fonts/arial.ttf"


def clip(path, label, seconds, audio=(("eng", 440),), subtitles=(), audio_codec="aac"):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    safe = label.replace("'", "").replace(":", "")
    video = (f"testsrc2=size=640x360:rate=24:duration={seconds},"
             f"drawtext=fontfile='{FONT}':text='{safe}':fontsize=40:fontcolor=white:box=1:boxcolor=black@0.6:x=30:y=30,"
             f"drawtext=fontfile='{FONT}':text='%{{pts\\:hms}}':fontsize=34:fontcolor=yellow:box=1:boxcolor=black@0.6:x=30:y=300")
    args = ["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", video]
    for _, freq in audio:
        args += ["-f", "lavfi", "-i", f"sine=frequency={freq}:duration={seconds}"]
    for _, srt in subtitles:
        args += ["-i", srt]
    args += ["-map", "0:v"]
    for i in range(len(audio)):
        args += ["-map", f"{i + 1}:a"]
    for i in range(len(subtitles)):
        args += ["-map", f"{len(audio) + 1 + i}:s"]
    args += ["-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", audio_codec]
    if audio_codec == "dca":
        args += ["-strict", "-2", "-ar", "48000"]
    if subtitles:
        args += ["-c:s", "srt"]
    for i, (lang, _) in enumerate(audio):
        args += [f"-metadata:s:a:{i}", f"language={lang}"]
    for i, (lang, _) in enumerate(subtitles):
        args += [f"-metadata:s:s:{i}", f"language={lang}"]
    args.append(path)
    subprocess.run(args, check=True)


THEME = ("0.5*sin(2*PI*t*220*pow(2\\,mod(floor(t*2.5)*7\\,12)/12))"
         "+0.3*sin(2*PI*t*110*pow(2\\,mod(floor(t*1.25)*5\\,12)/12))")


def own_melody(k):
    return f"0.5*sin(2*PI*t*{310 + k * 47}*pow(2\\,mod(floor(t*{3 + k % 4})*{k + 2}\\,9)/12))"


def episode(path, label, pre, seed):
    """An episode with an intro: pre seconds of its own melody, the shared 30 s theme, 15 s more of its own."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    total = pre + 45
    video = (f"testsrc2=size=640x360:rate=24:duration={total},"
             f"drawtext=fontfile='{FONT}':text='{label}':fontsize=40:fontcolor=white:box=1:boxcolor=black@0.6:x=30:y=30,"
             f"drawtext=fontfile='{FONT}':text='%{{pts\\:hms}}':fontsize=34:fontcolor=yellow:box=1:boxcolor=black@0.6:x=30:y=300")
    audio = (f"aevalsrc=exprs={own_melody(seed)}:d={pre}:s=44100[p];aevalsrc=exprs={THEME}:d=30:s=44100[t];"
             f"aevalsrc=exprs={own_melody(seed + 10)}:d=15:s=44100[q];[p][t][q]concat=n=3:v=0:a=1[a]")
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "lavfi", "-i", video, "-filter_complex", audio,
                    "-map", "0:v", "-map", "[a]", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-metadata:s:a:0", "language=eng", "-shortest", path], check=True)


def srt(path, lines):
    with open(path, "w", encoding="utf-8") as f:
        for i, (start, end, text) in enumerate(lines, 1):
            f.write(f"{i}\n00:00:{start:02},000 --> 00:00:{end:02},000\n{text}\n\n")
    return path


def art(w, h, c1, c2, label, path):
    image = Image.new("RGB", (w, h))
    draw = ImageDraw.Draw(image)
    for y in range(h):
        t = y / h
        draw.line([(0, y), (w, y)], fill=tuple(int(c1[i] * (1 - t) + c2[i] * t) for i in range(3)))
    draw.text((w // 12, h // 2), label, fill=(255, 255, 255), font=ImageFont.truetype("arial.ttf", max(18, w // 14)))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    image.save(path, quality=90)


def main(vault):
    if os.path.exists(vault):
        shutil.rmtree(vault)
    pack = os.path.join(vault, "Packs", "xmen")
    os.makedirs(pack)
    os.makedirs(os.path.join(vault, "Vault"))
    for name in os.listdir(os.path.join(REPO, "packs", "xmen")):  # pack.json, timeline.json, themes.json, ...
        if name.endswith(".json"):
            shutil.copy(os.path.join(REPO, "packs", "xmen", name), pack)
    shutil.copytree(os.path.join(REPO, "packs", "xmen", "dossiers"), os.path.join(pack, "dossiers"))
    films = os.path.join(pack, "Films")
    work = os.path.join(vault, "_work")
    os.makedirs(work)

    en = srt(os.path.join(work, "en.srt"), [(2, 8, "English subtitle line one."), (10, 18, "English subtitle line two."), (20, 38, "English subtitles keep going.")])
    es = srt(os.path.join(work, "es.srt"), [(2, 8, "Subtítulo en español, uno."), (10, 18, "Subtítulo en español, dos."), (20, 38, "Siguen los subtítulos.")])
    clip(os.path.join(films, "Logan (2017).mkv"), "TEST Logan", 40, audio=(("eng", 440), ("spa", 660)), subtitles=(("eng", en), ("spa", es)))
    clip(os.path.join(films, "X-Men Apocalypse (2016).mkv"), "TEST Apocalypse DTS", 20, audio_codec="dca")
    for name in ["X-Men (2000)", "X2 (2003)", "X-Men The Last Stand (2006)", "X-Men Origins Wolverine (2009)",
                 "X-Men First Class (2011)", "The Wolverine (2013)", "X-Men Days of Future Past (2014)",
                 "X-Men Days of Future Past (2014) {edition-Rogue Cut}", "Dark Phoenix (2019)", "Deadpool (2016)"]:
        clip(os.path.join(films, name + ".mkv"), "TEST " + name.split(" {")[0], 20)
    season = os.path.join(pack, "Series", "X-Men '97", "Season 01")
    for e in range(1, 11):
        episode(os.path.join(season, f"X-Men '97 - S01E{e:02}.mkv"), f"TEST X-Men 97 S01E{e:02}", 5 + (e * 3) % 10, e)
    shutil.rmtree(work)
    # A sidecar subtitle file next to X2, to test external subtitles.
    srt(os.path.join(films, "X2 (2003).en.srt"), [(1, 6, "Sidecar subtitle file, line one."), (8, 18, "Sidecar subtitle file, line two.")])

    a = os.path.join(pack, ".cache", "art")
    m = os.path.join(pack, ".cache", "metadata")
    art(780, 1170, (120, 40, 20), (20, 10, 10), "TEST POSTER\nLogan", f"{a}/logan/poster.jpg")
    art(1920, 1080, (90, 60, 30), (15, 15, 20), "TEST BACKDROP - Logan", f"{a}/logan/backdrop.jpg")
    art(780, 1170, (30, 60, 140), (10, 10, 40), "TEST POSTER\nX-Men '97", f"{a}/xmen-97/poster.jpg")
    art(1920, 1080, (40, 70, 160), (20, 10, 50), "TEST BACKDROP - X-Men '97", f"{a}/xmen-97/backdrop.jpg")
    for e in range(1, 4):
        art(300, 169, (50, 80, 170), (30, 20, 70), f"TEST STILL E{e}", f"{a}/xmen-97/s01e{e:02}.jpg")
    os.makedirs(f"{m}/xmen-97", exist_ok=True)
    json.dump({"id": 263115, "title": "Logan", "release_date": "2017-03-03", "runtime": 137, "vote_average": 7.8,
               "tagline": "Test tagline text.", "overview": "Test overview: placeholder metadata written by the test vault script, not from TMDB.",
               "genres": [{"name": "Action"}, {"name": "Drama"}], "credits": {"cast": [{"name": "Test Actor A", "character": "Logan / X-24"},
                                   {"name": "Test Actor B", "character": "Charles Xavier"},
                                   {"name": "Test Actor C", "character": "Laura"},
                                   {"name": "Test Actor D", "character": "Caliban"}]},
               "release_dates": {"results": [{"iso_3166_1": "US", "release_dates": [{"certification": "R"}]}]}},
              open(f"{m}/logan.json", "w"))
    json.dump({"id": 138502, "name": "X-Men '97", "first_air_date": "2024-03-20", "overview": "Test overview for the series (placeholder).",
               "genres": [{"name": "Animation"}], "content_ratings": {"results": [{"iso_3166_1": "US", "rating": "TV-PG"}]}},
              open(f"{m}/xmen-97.json", "w"))
    json.dump({"season_number": 1, "name": "Season 1",
               "credits": {"cast": [{"name": f"Test Voice {c}", "character": f"{c} (voice)"} for c in ("Storm", "Cyclops", "Jean Grey", "Wolverine")]},
               "episodes": [
        {"episode_number": i, "name": f"Test Episode {i}", "runtime": 1, "overview": f"Placeholder overview for episode {i}.",
         "guest_stars": [{"name": "Test Guest", "character": "Bishop (voice)"}] if i == 2 else []} for i in range(1, 11)]},
        open(f"{m}/xmen-97/season-01.json", "w"))

    cli = os.path.join(REPO, "src", "Vault.Cli", "bin", "Debug", "net10.0", "vault.dll")
    subprocess.run(["dotnet", cli, "--root", vault, "scan"], check=True)

    # Some progress: S01E01 watched; Logan 15 s into its 40 s.
    db = sqlite3.connect(os.path.join(vault, "Vault", "library.db"))
    now = int((time.time() + 62135596800) * 1e7)
    rows = [("Series/X-Men '97/Season 01/X-Men '97 - S01E01.mkv", 53000, 53000, 1, 0),
            ("Films/Logan (2017).mkv", 15000, 40000, 0, 1)]
    for rel, pos, dur, watched, order in rows:
        db.execute("INSERT OR REPLACE INTO progress VALUES ('xmen', ?, ?, ?, ?, ?)", (rel, pos, dur, watched, now + order * 10_000_000))
    db.commit()
    print("test vault ready:", vault)


if __name__ == "__main__":
    main(sys.argv[1])
