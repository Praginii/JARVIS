"""
JARVIS Local Camera Vision & Offline Face Recognition Helper.
Primary engine: OpenCV Zoo YuNet (MIT) + SFace (Apache-2.0) — zero cloud leaks, zero license keys,
~99.6% LFW accuracy with 5-point landmark alignment and 128-D deep embeddings.
Automatically falls back to OpenCV Haar + Sobel descriptor if ONNX models are not installed.
Face embeddings stay strictly local inside <data_dir>/faces/.
"""
import argparse
import base64
import json
import re
import sys
import time
from pathlib import Path

import cv2
import numpy as np

YUNET_FILE = "face_detection_yunet_2023mar.onnx"
SFACE_FILE = "face_recognition_sface_2021dec.onnx"
SFACE_COSINE_THRESHOLD = 0.32
HAAR_COSINE_THRESHOLD = 0.62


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
    for _ in range(4):
        cap.read()
    return cap


def find_models(faces_dir: Path) -> tuple[Path | None, Path | None]:
    script_dir = Path(__file__).resolve().parent
    roots = [
        faces_dir.parent / "models" / "vision",
        script_dir.parent / "models" / "vision",
        script_dir / "models" / "vision",
    ]
    yunet = sface = None
    for r in roots:
        if yunet is None and (r / YUNET_FILE).is_file():
            yunet = r / YUNET_FILE
        if sface is None and (r / SFACE_FILE).is_file():
            sface = r / SFACE_FILE
    return yunet, sface


class FaceEngine:
    def __init__(self, faces_dir: Path, threshold: float | None = None):
        self.yunet_path, self.sface_path = find_models(faces_dir)
        self.use_sface = (
            self.yunet_path is not None
            and self.sface_path is not None
            and hasattr(cv2, "FaceDetectorYN")
            and hasattr(cv2, "FaceRecognizerSF")
        )
        if self.use_sface:
            self.engine_name = "yunet+sface"
            self.threshold = float(threshold) if threshold is not None else SFACE_COSINE_THRESHOLD
            self.detector = cv2.FaceDetectorYN.create(
                str(self.yunet_path), "", (640, 480),
                score_threshold=0.72, nms_threshold=0.3, top_k=20,
            )
            self.recognizer = cv2.FaceRecognizerSF.create(str(self.sface_path), "")
            self.cascade = None
        else:
            self.engine_name = "haar+sobel"
            self.threshold = float(threshold) if threshold is not None else HAAR_COSINE_THRESHOLD
            self.detector = None
            self.recognizer = None
            cas_path = cv2.data.haarcascades + "haarcascade_frontalface_default.xml"
            self.cascade = cv2.CascadeClassifier(cas_path)
            if self.cascade.empty():
                raise RuntimeError("OpenCV Haar face cascade failed to load.")

    def detect(self, frame: np.ndarray, gray: np.ndarray):
        """Returns list of (box=(x,y,w,h), raw_row_or_none, det_score)."""
        if self.use_sface:
            h, w = frame.shape[:2]
            self.detector.setInputSize((w, h))
            _, faces = self.detector.detect(frame)
            if faces is None or len(faces) == 0:
                return []
            out = []
            for row in faces:
                x, y, fw, fh = [int(v) for v in row[:4]]
                score = float(row[-1])
                if fw >= 36 and fh >= 36:
                    out.append(((x, y, fw, fh), row, score))
            out.sort(key=lambda item: item[0][2] * item[0][3], reverse=True)
            return out

        eq = cv2.equalizeHist(gray)
        faces = self.cascade.detectMultiScale(eq, scaleFactor=1.15, minNeighbors=5, minSize=(48, 48))
        if len(faces) == 0:
            return []
        items = [((int(x), int(y), int(w), int(h)), None, 1.0) for (x, y, w, h) in faces]
        items.sort(key=lambda item: item[0][2] * item[0][3], reverse=True)
        return items

    def embed(self, frame: np.ndarray, gray: np.ndarray, box, row) -> np.ndarray:
        if self.use_sface and row is not None:
            aligned = self.recognizer.alignCrop(frame, row)
            feat = self.recognizer.feature(aligned).astype(np.float32).flatten()
            norm = float(np.linalg.norm(feat))
            return feat / norm if norm > 1e-6 else feat

        # Fallback Haar + Sobel descriptor
        x, y, w, h = box
        crop = gray[max(0, y):y + h, max(0, x):x + w]
        resized = cv2.resize(crop, (64, 64), interpolation=cv2.INTER_AREA)
        resized = cv2.equalizeHist(resized).astype(np.float32) / 255.0
        small = cv2.resize(resized, (16, 16), interpolation=cv2.INTER_AREA).flatten()
        small = small - np.mean(small)
        gx = cv2.Sobel(resized, cv2.CV_32F, 1, 0, ksize=3)
        gy = cv2.Sobel(resized, cv2.CV_32F, 0, 1, ksize=3)
        mag = cv2.magnitude(gx, gy)
        mag_small = cv2.resize(mag, (16, 16), interpolation=cv2.INTER_AREA).flatten()
        mag_small = mag_small - np.mean(mag_small)
        vec = np.concatenate([small, mag_small]).astype(np.float32)
        norm = float(np.linalg.norm(vec))
        return vec / norm if norm > 1e-6 else vec

    def match(self, emb: np.ndarray, gallery: list[tuple[str, list[np.ndarray], str]]) -> tuple[str, float]:
        best_name, best_score = "Unknown", 0.0
        target_eng = "sface" if self.use_sface else "haar"
        for name, refs, eng in gallery:
            if eng != target_eng:
                continue
            # Score against all stored pose vectors (centroid + diverse enrollment samples) and keep best match.
            person_best = -1.0
            for ref in refs:
                if ref.shape != emb.shape:
                    continue
                if self.use_sface:
                    sc = float(self.recognizer.match(
                        emb.reshape(1, -1).astype(np.float32),
                        ref.reshape(1, -1).astype(np.float32),
                        cv2.FaceRecognizerSF_FR_COSINE,
                    ))
                else:
                    sc = float(np.dot(emb, ref))
                if sc > person_best:
                    person_best = sc
            if person_best > best_score:
                best_score = person_best
                best_name = name
        return (best_name, best_score) if best_score >= self.threshold else ("Unknown", best_score)


def load_gallery(faces_dir: Path) -> tuple[list[tuple[str, list[np.ndarray], str]], int]:
    gallery = []
    legacy_count = 0
    if not faces_dir.exists():
        return gallery, 0
    for npz_path in faces_dir.glob("*.npz"):
        try:
            data = np.load(npz_path, allow_pickle=False)
            name = str(data["name"].item())
            emb = data["embedding"].astype(np.float32).flatten()
            eng = str(data["engine"].item()) if "engine" in data else ("sface" if emb.shape[0] == 128 else "haar")
            if eng == "haar":
                legacy_count += 1
            refs = [emb]
            if "embeddings" in data:
                arr = data["embeddings"].astype(np.float32)
                if arr.ndim == 2:
                    refs.extend([arr[i].flatten() for i in range(arr.shape[0])])
            gallery.append((name, refs, eng))
        except Exception:
            continue
    return gallery, legacy_count


def annotate(frame: np.ndarray, gray: np.ndarray, detections, engine: FaceEngine, gallery):
    results = []
    out = frame.copy()
    for box, row, det_score in detections:
        x, y, w, h = box
        emb = engine.embed(frame, gray, box, row)
        name, score = engine.match(emb, gallery)
        color = (0, 220, 120) if name != "Unknown" else (0, 180, 255)
        cv2.rectangle(out, (x, y), (x + w, y + h), color, 2)
        if name != "Unknown":
            pct = max(0, min(100, int(round(score * 100))))
            label = f"{name} ({pct}%)"
        else:
            label = f"Unknown ({int(round(det_score * 100))}%)" if engine.use_sface else "Unknown"
        cv2.putText(out, label, (x, max(22, y - 8)), cv2.FONT_HERSHEY_SIMPLEX, 0.6, color, 2, cv2.LINE_AA)
        # Subtle 5-point landmarks when YuNet is active
        if engine.use_sface and row is not None and len(row) >= 14:
            for li in range(5):
                lx, ly = int(row[4 + li * 2]), int(row[5 + li * 2])
                cv2.circle(out, (lx, ly), 2, (255, 220, 80), -1)
        results.append({
            "name": name,
            "confidence": round(score, 3),
            "det_score": round(det_score, 3),
            "engine": engine.engine_name,
            "box": [x, y, w, h],
        })
    tag = "SFace+YuNet" if engine.use_sface else "Haar"
    cv2.putText(out, tag, (10, 24), cv2.FONT_HERSHEY_SIMPLEX, 0.55, (180, 240, 255), 1, cv2.LINE_AA)
    return out, results


def encode_jpeg(frame: np.ndarray, quality: int = 75) -> str:
    ok, buf = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), quality])
    if not ok:
        raise RuntimeError("JPEG encoding failed.")
    return base64.b64encode(buf.tobytes()).decode("ascii")


def cmd_snapshot(args):
    faces_dir = Path(args.faces_dir)
    gallery, legacy = load_gallery(faces_dir)
    engine = FaceEngine(faces_dir, threshold=args.threshold)
    cap = open_camera(args.camera)
    try:
        ok, frame = cap.read()
        if not ok:
            raise RuntimeError("Failed to read frame from webcam.")
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        dets = engine.detect(frame, gray)
        out, meta = annotate(frame, gray, dets, engine, gallery)
        print(json.dumps({
            "ok": True,
            "engine": engine.engine_name,
            "legacy_faces": legacy,
            "re_enroll_needed": engine.use_sface and legacy > 0,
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
    engine = FaceEngine(faces_dir)
    cap = open_camera(args.camera)
    samples = []
    target_samples = 12 if engine.use_sface else 5
    try:
        deadline = time.time() + 16.0
        while len(samples) < target_samples and time.time() < deadline:
            ok, frame = cap.read()
            if not ok:
                continue
            gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
            dets = engine.detect(frame, gray)
            if len(dets) == 1 and dets[0][0][2] >= 56 and dets[0][0][3] >= 56:
                box, row, _ = dets[0]
                samples.append(engine.embed(frame, gray, box, row))
                time.sleep(0.22)
            else:
                time.sleep(0.1)
    finally:
        cap.release()
    if len(samples) < 2:
        print(json.dumps({
            "ok": False,
            "engine": engine.engine_name,
            "error": f"Need 1 clear face in front of the camera (captured {len(samples)} samples).",
        }))
        return
    avg = np.mean(np.stack(samples, axis=0), axis=0).astype(np.float32)
    norm = float(np.linalg.norm(avg))
    if norm > 1e-6:
        avg = avg / norm
    path = faces_dir / f"{slugify(name)}.npz"
    eng_tag = "sface" if engine.use_sface else "haar"
    np.savez_compressed(
        path,
        name=np.array(name),
        embedding=avg,
        embeddings=np.stack(samples, axis=0).astype(np.float32),
        samples=np.array(len(samples)),
        engine=np.array(eng_tag),
    )
    print(json.dumps({"ok": True, "engine": engine.engine_name, "name": name, "samples": len(samples), "path": str(path)}))


def cmd_live(args):
    faces_dir = Path(args.faces_dir)
    gallery, legacy = load_gallery(faces_dir)
    engine = FaceEngine(faces_dir, threshold=args.threshold)
    cap = open_camera(args.camera)
    prev_small = None
    last_emit = 0.0
    last_reload = time.time()
    interval = max(0.2, float(args.interval))
    try:
        print(json.dumps({
            "type": "ready",
            "camera": args.camera,
            "engine": engine.engine_name,
            "faces_loaded": len(gallery),
            "legacy_faces": legacy,
        }), flush=True)
        while True:
            ok, frame = cap.read()
            if not ok:
                time.sleep(0.1)
                continue
            now = time.time()
            if now - last_reload > 5.0:
                gallery, legacy = load_gallery(faces_dir)
                last_reload = now

            gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
            small = cv2.resize(gray, (80, 60))
            motion = 0.0
            if prev_small is not None:
                diff = cv2.absdiff(small, prev_small)
                motion = float(np.mean(diff)) / 255.0
            prev_small = small

            dets = engine.detect(frame, gray)
            out, meta = annotate(frame, gray, dets, engine, gallery)

            if args.window:
                cv2.imshow("JARVIS Live Camera Vision (press Q to close)", out)
                if (cv2.waitKey(1) & 0xFF) in (ord("q"), 27):
                    print(json.dumps({"type": "closed"}), flush=True)
                    break

            if now - last_emit >= interval:
                last_emit = now
                print(json.dumps({
                    "type": "frame",
                    "engine": engine.engine_name,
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
    ps.add_argument("--threshold", type=float, default=None)

    pr = sub.add_parser("register")
    pr.add_argument("--faces-dir", required=True)
    pr.add_argument("--name", required=True)
    pr.add_argument("--camera", type=int, default=0)

    pl = sub.add_parser("live")
    pl.add_argument("--faces-dir", required=True)
    pl.add_argument("--camera", type=int, default=0)
    pl.add_argument("--interval", type=float, default=1.2)
    pl.add_argument("--quality", type=int, default=70)
    pl.add_argument("--threshold", type=float, default=None)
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
