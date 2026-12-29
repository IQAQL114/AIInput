import argparse
import os
import sys
from pathlib import Path


def configure_project_cache() -> None:
    project_root = Path(os.environ.get("AI_INPUT_HOME", Path(__file__).resolve().parents[1]))
    cache_root = project_root / "cache"
    temp_root = cache_root / "tmp"
    model_cache_root = cache_root / "model-cache"
    for path in (cache_root, temp_root, model_cache_root):
        path.mkdir(parents=True, exist_ok=True)

    os.environ.setdefault("TMP", str(temp_root))
    os.environ.setdefault("TEMP", str(temp_root))
    os.environ.setdefault("XDG_CACHE_HOME", str(model_cache_root))
    os.environ.setdefault("HF_HOME", str(model_cache_root / "huggingface"))
    os.environ.setdefault("HF_HUB_CACHE", str(model_cache_root / "huggingface" / "hub"))
    os.environ.setdefault("HUGGINGFACE_HUB_CACHE", str(model_cache_root / "huggingface" / "hub"))
    os.environ.setdefault("TRANSFORMERS_CACHE", str(model_cache_root / "huggingface" / "transformers"))
    os.environ.setdefault("MODELSCOPE_CACHE", str(model_cache_root / "modelscope"))
    os.environ.setdefault("TORCH_HOME", str(model_cache_root / "torch"))
    os.environ.setdefault("PIP_CACHE_DIR", str(model_cache_root / "pip"))
    os.environ.setdefault("PYTHONPYCACHEPREFIX", str(cache_root / "pycache"))


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Transcribe one audio file with Qwen3-ASR.")
    parser.add_argument("--input", help="Input audio file path.")
    parser.add_argument("--output", help="Output text file path.")
    parser.add_argument("--model", default="Qwen/Qwen3-ASR-0.6B", help="Qwen3-ASR model id or local path.")
    parser.add_argument("--language", default="Chinese", help='Language hint, e.g. "Chinese", "English", or "auto".')
    parser.add_argument("--device", default="cuda:0", help="cuda:0 or cpu.")
    parser.add_argument("--dtype", default="bfloat16", choices=["bfloat16", "float16", "float32"], help="Model dtype.")
    parser.add_argument("--max-new-tokens", type=int, default=256, help="Maximum generated tokens.")
    parser.add_argument("--max-memory-gpu", default="", help="GPU memory cap for hybrid offload, e.g. 640MiB")
    parser.add_argument("--download-only", action="store_true", help="Only preload the model into the project cache.")
    return parser.parse_args()


def get_dtype(torch, dtype_name: str):
    if dtype_name == "float16":
        return torch.float16
    if dtype_name == "float32":
        return torch.float32
    return torch.bfloat16


def normalize_language(language: str):
    language = language.strip()
    if not language or language.lower() == "auto":
        return None
    return language


def main() -> int:
    configure_project_cache()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(encoding="utf-8")
    args = parse_args()
    args.model = os.path.expandvars(args.model)
    if not args.download_only and (not args.input or not args.output):
        raise SystemExit("--input and --output are required unless --download-only is used.")

    import torch
    from qwen_asr import Qwen3ASRModel

    load_kwargs = dict(
        dtype=get_dtype(torch, args.dtype),
        device_map=args.device,
        max_inference_batch_size=1,
        max_new_tokens=args.max_new_tokens,
    )
    if args.max_memory_gpu:
        load_kwargs["device_map"] = "auto"
        load_kwargs["max_memory"] = {0: args.max_memory_gpu, "cpu": "24GiB"}
    model = Qwen3ASRModel.from_pretrained(args.model, **load_kwargs)

    if args.download_only:
        print(f"Model ready: {args.model}")
        return 0

    results = model.transcribe(
        audio=args.input,
        language=normalize_language(args.language),
    )
    text = results[0].text.strip() if results else ""

    output_path = Path(args.output)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(text, encoding="utf-8")
    print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
