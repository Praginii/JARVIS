"""
JARVIS Local Camera Vision & Face Recognition Helper.
Uses already-installed OpenCV (cv2) + NumPy — zero cloud biometrics leaks.
Face embeddings stay strictly local inside <data_dir>/faces/.
"""
import argparse
import base64
import json
import os
import re
import sys
import time
from pathlib import Path

import cv2
import numpy as np


def slugify(name: str) -> str:
    s = re.sub(r"[^\w-]+", "-", name.strip().lower()).strip("-")
    return s[:48] or "person"


def open_camera(index: int = 0):
    cap = cv2.VideoCapture(index, cv2.CAP_DSHOW)
    if not cap.isOpened():
        cap = cv2.VideoCapture(index)
    if not cap.isOpened():
        raise RuntimeError(f"Could not open webcam index {index}.")
    cap.set(cv2.CAP_PROP_FRAME_WIDTH, 640)
    cap.set(cv2.CAP_PROP_FRAME_HEIGHT, 480)
    # Warm up auto-exposure briefly
    for _ in range(4):
        cap.read()
    return cap


def load_detector():
    cas_path = cv2.data.haarcascades + "haarcascade_frontalface_default.xml"
    cas = cv2.CascadeClassifier(cas_path)
    if cas.empty():
        raise RuntimeError("OpenCV Haar face cascade failed to load.")
    return cas


def detect_faces(gray: np.ndarray, cas) -> list[tuple[int, int, int, int]]:
    eq = cv2.equalizeHist(gray)
    faces = cas.detectMultiScale(eq, scaleFactor=1.15, minNeighbors=5, minSize=(48, 48))
    if len(faces) == 0:
        return []
    return sorted([(int(x), int(y), int(w), int(h)) for (x, y, w, h) in faces], key=lambda f: f[2] * f[3], reverse=True)


def face_embedding(gray: np.ndarray, box: tuple[int, int, int, int]) -> np.ndarray:
    """Compact offline face descriptor (normalized Sobel gradient magnitude + spatial intensity grid)."""
    x, y, w, h = box
    crop = gray[max(0, y):y + h, max(0, x):x + w]
    resized = cv2.resize(crop, (64, 64), interpolation=cv2.INTER_AREA)
    resized = cv2.equalizeHist(resized).astype(np.float32) / 255.0
    # 1. Low-res appearance grid (16x16 = 256)
    small = cv2.resize(resized, (16, 16), interpolation=cv2.INTER_AREA).flatten()
    small = small - np.mean(small)
    # 2. Gradient structure (16x16 = 256)
    gx = cv2.Sobel(resized, cv2.CV_32F, 1, 0, ksize=3)
    gy = cv2.Sobel(resized, cv2.CV_32F, 0, 1, ksize=3)
    mag = cv2.magnitude(gx, gy)
    mag_small = cv2.resize(mag, (16, 16), interpolation=cv2.INTER_AREA).flatten()
    mag_small = mag_small - np.mean(mag_small)
    vec = np.concatenate([small, mag_small]).astype(np.float32)
    norm = float(np.linalg.norm(vec))
    return vec / norm if norm > 1e-6 else vec


def load_gallery(faces_dir: Path) -> list[tuple[str, np.ndarray]]:
    gallery = []
    if not faces_dir.exists():
        return gallery
    for npz_path in faces_dir.glob("*.npz"):
        try:
            data = np.load(npz_path, allow_pickle=False)
            name = str(data["name"].item())
            emb = data["embedding"].astype(np.float32)
            gallery.append((name, emb))
        except Exception:
            continue
    return gallery


def recognize(emb: np.ndarray, gallery: list[tuple[str, np.ndarray]], threshold: float = 0.62) -> tuple[str, float]:
    best_name, best_score = "Unknown", 0.0
    for name, ref in gallery:
        if ref.shape != emb.shape:
            continue
        score = float(np.dot(emb, ref))
        if score > best_score:
            best_score = score
            best_name = name
    return (best_name, best_score) if best_score >= threshold else ("Unknown", best_score)


def annotate(frame: np.ndarray, gray: np.ndarray, faces: list[tuple[int, int, int, int]], gallery):
    results = []
    out = frame.copy()
    for box in faces:
        x, y, w, h = box
        emb = face_embedding(gray, box)
        name, score = recognize(emb, gallery)
        color = (0, 220, 120) if name != "Unknown" else (0, 180, 255)
        cv2.rectangle(out, (x, y), (x + w, y + h), color, 2)
        label = f"{name} ({score:.2f})" if name != "Unknown" else "Unknown"
        cv2.putText(out, label, (x, max(20, y - 8)), cv2.FONT_HERSHEY_SIMPLEX, 0.6, color, 2, cv2.LINE_AA)
        results.append({"name": name, "confidence": round(score, 3), "box": [x, y, w, h]})
    return out, results


def encode_jpeg(frame: np.ndarray, quality: int = 75) -> str:
    ok, buf = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), quality])
    if not ok:
        raise RuntimeError("JPEG encoding failed.")
    return base64.b64encode(buf.tobytes()).decode("ascii")


def cmd_snapshot(args):
    faces_dir = Path(args.faces_dir)
    gallery = load_gallery(faces_dir)
    cas = load_detector()
    cap = open_camera(args.camera)
    try:
        ok, frame = cap.read()
        if not ok:
            raise RuntimeError("Failed to read frame from webcam.")
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        faces = detect_faces(gray, cas)
        out, meta = annotate(frame, gray, faces, gallery)
        print(json.dumps({
            "ok": True,
            "width": int(out.shape[1]),
            "height": int(out.shape[0]),
            "faces": meta,
            "jpeg": encode_jpeg(out, args.quality),
        }))
    finally:
        cap.release()


def cmd_register(args):
    faces_dir = Path(args.faces_dir)
    faces_dir.mkdir(parents=True, exist_ok=True)
    name = args.name.strip()
    if len(name) < 2:
        raise RuntimeError("Name must be at least 2 characters.")
    cas = load_detector()
    cap = open_camera(args.camera)
    samples = []
    try:
        deadline = time.time() + 12.0
        while len(samples) < 5 and time.time() < deadline:
            ok, frame = cap.read()
            if not ok:
                continue
            gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
            faces = detect_faces(gray, cas)
            if len(faces) == 1:
                samples.append(face_embedding(gray, faces[0]))
                time.sleep(0.25)
            else:
                time.sleep(0.1)
    finally:
        cap.release()
    if len(samples) < 2:
        print(json.dumps({"ok": False, "error": f"Need 1 clear face in front of the camera (captured {len(samples)} samples)."}))
        return
    avg = np.mean(np.stack(samples, axis=0), axis=0).astype(np.float32)
    norm = float(np.linalg.norm(avg))
    if norm > 1e-6:
        avg = avg / norm
    path = faces_dir / f"{slugify(name)}.npz"
    np.savez_compressed(path, name=np.array(name), embedding=avg, samples=np.array(len(samples)))
    print(json.dumps({"ok": True, "name": name, "samples": len(samples), "path": str(path)}))


def cmd_live(args):
    faces_dir = Path(args.faces_dir)
    gallery = load_gallery(faces_dir)
    cas = load_detector()
    cap = open_camera(args.camera)
    prev_small = None
    last_emit = 0.0
    last_reload = time.time()
    interval = max(0.2, float(args.interval))
    try:
        print(json.dumps({"type": "ready", "camera": args.camera, "faces_loaded": len(gallery)}), flush=True)
        while True:
            ok, frame = cap.read()
            if not ok:
                time.sleep(0.1)
                continue
            now = time.time()
            if now - last_reload > 5.0:
                gallery = load_gallery(faces_dir)
                last_reload = now

            gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
            small = cv2.resize(gray, (80, 60))
            motion = 0.0
            if prev_small is not None:
                diff = cv2.absdiff(small, prev_small)
                motion = float(np.mean(diff)) / 255.0
            prev_small = small

            faces = detect_faces(gray, cas)
            out, meta = annotate(frame, gray, faces, gallery)

            if args.window:
                cv2.imshow("JARVIS Live Camera Vision (press Q to close)", out)
                if (cv2.waitKey(1) & 0xFF) in (ord("q"), 27):
                    print(json.dumps({"type": "closed"}), flush=True)
                    break

            if now - last_emit >= interval:
                last_emit = now
                print(json.dumps({
                    "type": "frame",
                    "faces": meta,
                    "motion": round(motion, 4),
                    "jpeg": encode_jpeg(out, args.quality),
                }), flush=True)
            else:
                time.sleep(0.02)
    except KeyboardInterrupt:
        pass
    finally:
        cap.release()
        if args.window:
            cv2.destroyAllWindows()


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)

    ps = sub.add_parser("snapshot")
    ps.add_argument("--faces-dir", required=True)
    ps.add_argument("--camera", type=int, default=0)
    ps.add_argument("--quality", type=int, default=75)

    pr = sub.add_parser("register")
    pr.add_argument("--faces-dir", required=True)
    pr.add_argument("--name", required=True)
    pr.add_argument("--camera", type=int, default=0)

    pl = sub.add_parser("live")
    pl.add_argument("--faces-dir", required=True)
    pl.add_argument("--camera", type=int, default=0)
    pl.add_argument("--interval", type=float, default=1.2)
    pl.add_argument("--quality", type=int, default=70)
    pl.add_argument("--window", action="store_true")

    args = p.parse_args()
    try:
        if args.cmd == "snapshot":
            cmd_snapshot(args)
        elif args.cmd == "register":
            cmd_register(args)
        elif args.cmd == "live":
            cmd_live(args)
    except Exception as e:
        print(json.dumps({"ok": False, "type": "error", "error": str(e)}), flush=True)
        sys.exit(1)


if __name__ == "__main__":
    main()
