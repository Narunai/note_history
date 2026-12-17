import argparse
import json
import os
import sys


def emit(payload: dict) -> None:
    sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")

    parser = argparse.ArgumentParser(description="Download OpenVINO Whisper model for offline NotMEM transcription")
    parser.add_argument("--repo-id", required=True)
    parser.add_argument("--target-dir", required=True)
    args = parser.parse_args()

    os.makedirs(args.target_dir, exist_ok=True)
    emit({"event": "progress", "message": f"กำลังดาวน์โหลดโมเดล {args.repo_id}..."})

    from huggingface_hub import snapshot_download

    snapshot_download(
        repo_id=args.repo_id,
        local_dir=args.target_dir,
    )

    emit({"event": "done", "target_dir": args.target_dir})
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
