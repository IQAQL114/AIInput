import argparse
from email.parser import BytesParser
from email.policy import default
import json
import os
import sys
import tempfile
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


def _is_process_alive(pid: int) -> bool:
    """判断给定 PID 的进程是否仍然存活（跨平台）。"""
    if pid <= 0:
        return False

    if os.name == "nt":
        import ctypes

        PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
        STILL_ACTIVE = 259
        kernel32 = ctypes.windll.kernel32
        handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not handle:
            return False
        try:
            exit_code = ctypes.c_ulong()
            if kernel32.GetExitCodeProcess(handle, ctypes.byref(exit_code)):
                return exit_code.value == STILL_ACTIVE
            return False
        finally:
            kernel32.CloseHandle(handle)

    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def watch_parent_process(parent_pid: int, interval_seconds: float = 2.0) -> None:
    """父进程（AIInput.exe）退出后立刻自我了断。

    否则本进程会变成孤儿：继续监听端口、占着显存，而新启动的 AIInput 又会拉起
    一个同样的常驻服务，两者抢同一个端口 —— 表现为「时好时坏 / 老是失败」。
    """
    if parent_pid <= 0:
        return

    while True:
        time.sleep(interval_seconds)
        if not _is_process_alive(parent_pid):
            print(f"[parent-watch] 父进程 {parent_pid} 已退出，正在停止常驻服务。", flush=True)
            os._exit(0)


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

    ffmpeg_bin = project_root / "tools" / "ffmpeg" / "bin"
    if ffmpeg_bin.is_dir():
        current_path = os.environ.get("PATH", "")
        os.environ["PATH"] = str(ffmpeg_bin) + (os.pathsep + current_path if current_path else "")


def get_dtype(torch, dtype_name: str):
    if dtype_name == "float16":
        return torch.float16
    if dtype_name == "float32":
        return torch.float32
    return torch.bfloat16


def normalize_language(language: str | None):
    if not language:
        return None
    language = language.strip()
    if not language or language.lower() == "auto":
        return None
    return language


class PunctuationRestorer:
    def __init__(self, model_path: str):
        self.model_path = os.path.expandvars(model_path).strip()
        self.model = None

    def load(self) -> None:
        if not self.model_path:
            return

        model_path = Path(self.model_path)
        if not model_path.is_file():
            raise FileNotFoundError(f"Punctuation model was not found: {model_path}")

        import sherpa_onnx

        model_config = sherpa_onnx.OfflinePunctuationModelConfig(
            ct_transformer=str(model_path),
            num_threads=2,
            provider="cpu",
        )
        if not model_config.validate():
            raise ValueError(f"Invalid punctuation model configuration: {model_path}")

        config = sherpa_onnx.OfflinePunctuationConfig(model=model_config)
        if not config.validate():
            raise ValueError(f"Invalid punctuation configuration: {model_path}")

        self.model = sherpa_onnx.OfflinePunctuation(config)

    def apply(self, text: str) -> str:
        text = text.strip()
        if not text or self.model is None:
            return text
        return self.model.add_punctuation(text).strip()


class AsrRuntime:
    def __init__(
        self,
        provider: str,
        model: str,
        device: str,
        dtype: str,
        language: str,
        max_new_tokens: int,
        punctuation_model: str,
        max_memory_gpu: str = "",
    ):
        self.provider = provider
        self.model_path = os.path.expandvars(model)
        self.device = device
        self.dtype = dtype
        self.language = language
        self.max_new_tokens = max_new_tokens
        self.max_memory_gpu = max_memory_gpu
        self.model = None
        self.punctuation = PunctuationRestorer(punctuation_model)
        # Serialize transcription calls: qwen3-asr (transformers) inference is
        # not thread-safe, and concurrent /transcribe requests would race,
        # deadlock, and pile up threads until the server stops responding.
        self._transcribe_lock = threading.Lock()

    def load(self) -> None:
        if self.provider == "qwen3-asr":
            import torch
            from qwen_asr import Qwen3ASRModel

            load_kwargs = dict(
                dtype=get_dtype(torch, self.dtype),
                device_map=self.device,
                max_inference_batch_size=1,
                max_new_tokens=self.max_new_tokens,
            )
            if self.max_memory_gpu:
                load_kwargs["device_map"] = "auto"
                load_kwargs["max_memory"] = {0: self.max_memory_gpu, "cpu": "24GiB"}
            self.model = Qwen3ASRModel.from_pretrained(self.model_path, **load_kwargs)
            return

        if self.provider == "sensevoice":
            from funasr import AutoModel

            self.model = AutoModel(
                model=self.model_path,
                device=self.device,
                vad_model="fsmn-vad",
                vad_kwargs={"max_single_segment_time": 30000},
            )
            return

        if self.provider == "paraformer":
            from funasr import AutoModel

            self.model = AutoModel(
                model=self.model_path,
                device=self.device,
                vad_model="fsmn-vad",
                vad_kwargs={"max_single_segment_time": 30000},
                punc_model="ct-punc",
            )
            return

        if self.provider == "fun-asr-nano":
            from funasr import AutoModel

            self.model = AutoModel(
                model=self.model_path,
                device=self.device,
            )
            return

        if self.provider == "dolphin":
            import dolphin

            model_dir = Path(self.model_path)
            model_name = model_dir.name
            if model_name not in {"base.cn", "small.cn"}:
                raise ValueError(f"Unsupported Dolphin model directory: {model_dir}")
            self.model = dolphin.load_model(model_name, model_dir=model_dir, device=self.device)
            return

        raise ValueError(f"Unsupported provider: {self.provider}")

    def load_punctuation(self) -> None:
        self.punctuation.load()

    def transcribe(self, audio_path: str) -> str:
        with self._transcribe_lock:
            return self._transcribe_unlocked(audio_path)

    def _transcribe_unlocked(self, audio_path: str) -> str:
        if self.model is None:
            raise RuntimeError("ASR model is not loaded.")

        if self.provider == "qwen3-asr":
            try:
                results = self.model.transcribe(
                    audio=audio_path,
                    language=normalize_language(self.language),
                )
            except Exception as exc:
                # qwen3-asr crashes on very short clips (conv padding < n_window*2
                # mel frames). Surface a friendly error instead of a raw 500.
                if "Padding size" in str(exc) or "input dimension" in str(exc):
                    raise ValueError(
                        "音频太短，无法识别（至少需要约 2 秒语音）。请重新录音。"
                    ) from exc
                raise
            text = results[0].text if results else ""
            return self.punctuation.apply(text)

        if self.provider == "dolphin":
            import torch
            from dolphin import transcribe

            result = None
            try:
                with torch.inference_mode():
                    result = transcribe(
                        self.model,
                        audio_path,
                        lang_sym="zh",
                        region_sym="CN",
                        decoding_method="attention_rescoring",
                        beam_size=10,
                    )
                return self.punctuation.apply(result.text_nospecial)
            finally:
                result = None
                if self.device.startswith("cuda"):
                    torch.cuda.synchronize(device=self.device)
                    torch.cuda.empty_cache()

        from funasr.utils.postprocess_utils import rich_transcription_postprocess

        if self.provider == "fun-asr-nano":
            result = self.model.generate(
                input=audio_path,
                cache={},
                language="zh",
                use_itn=True,
            )
        elif self.provider == "paraformer":
            result = self.model.generate(
                input=audio_path,
                cache={},
                use_itn=True,
                batch_size_s=60,
                merge_vad=True,
                merge_length_s=15,
            )
        else:
            result = self.model.generate(
                input=audio_path,
                cache={},
                language="zh",
                use_itn=True,
                batch_size_s=60,
                merge_vad=True,
                merge_length_s=15,
            )
        text = result[0].get("text", "") if result else ""
        return self.punctuation.apply(rich_transcription_postprocess(text))


def parse_content_length(value: str | None) -> int:
    try:
        length = int(value or "0")
    except ValueError as exc:
        raise ValueError("Invalid Content-Length.") from exc

    if length <= 0:
        raise ValueError("Empty request body.")
    return length


def parse_multipart_audio(body: bytes, content_type: str, content_length: int, temp_dir: Path) -> Path:
    if not content_type.lower().startswith("multipart/form-data"):
        raise ValueError("Expected multipart/form-data request.")

    message = BytesParser(policy=default).parsebytes(
        b"Content-Type: " + content_type.encode("utf-8") + b"\r\n"
        b"MIME-Version: 1.0\r\n"
        b"\r\n"
        + body
    )
    if not message.is_multipart():
        raise ValueError("Expected multipart/form-data request.")

    data = None
    for part in message.iter_parts():
        if part.get_param("name", header="content-disposition") != "file":
            continue

        data = part.get_payload(decode=True)
        break

    if data is None:
        raise ValueError("Multipart field 'file' was not found.")

    fd, path = tempfile.mkstemp(prefix="asr-", suffix=".wav", dir=temp_dir)
    with os.fdopen(fd, "wb") as output:
        output.write(data)
    return Path(path)


def _validate_wav(audio_path: Path) -> None:
    """Reject empty or corrupt WAV uploads before they reach the ASR model.

    The Windows client can produce 0-byte or truncated recordings when a
    capture is interrupted; librosa/audioread then raises EOFError deep
    inside the model call and leaves the temp file locked. Fail fast with
    a clear error instead.
    """
    try:
        size = audio_path.stat().st_size
    except OSError as exc:
        raise ValueError(f"无法读取上传的音频文件: {exc}")

    if size < 44:
        raise ValueError(f"上传的音频文件无效或为空（{size} 字节）。请重新录音。")

    with open(audio_path, "rb") as fh:
        header = fh.read(12)
    if header[:4] != b"RIFF" or header[8:12] != b"WAVE":
        raise ValueError("上传的音频不是有效的 WAV 文件。请重新录音。")

    import wave

    try:
        with wave.open(str(audio_path), "rb") as wf:
            frames = wf.getnframes()
            rate = wf.getframerate()
    except (EOFError, wave.Error) as exc:
        raise ValueError(f"上传的 WAV 文件损坏（{exc}）。请重新录音。")

    if frames <= 0:
        raise ValueError("上传的 WAV 文件没有音频数据。请重新录音。")
    if rate <= 0:
        raise ValueError(f"上传的 WAV 采样率无效（{rate}）。请重新录音。")

    # qwen3-asr's conv stack requires at least n_window*2 (200) mel frames
    # (~2 seconds at 16 kHz / 10 ms hop); shorter clips crash with
    # "Padding size should be less than the corresponding input dimension".
    duration_seconds = frames / rate
    if duration_seconds < 1.5:
        raise ValueError(
            f"录音太短（{duration_seconds:.1f} 秒），至少需要 1.5 秒语音。请重新录音。"
        )


def make_handler(runtime: AsrRuntime, temp_dir: Path):
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path != "/health":
                self.send_error(404)
                return
            self.send_json(
                {
                    "ok": True,
                    "provider": runtime.provider,
                    "model": runtime.model_path,
                    "punctuation_model": runtime.punctuation.model_path or None,
                }
            )

        def do_POST(self):
            if self.path != "/transcribe":
                self.send_error(404)
                return

            try:
                length = parse_content_length(self.headers.get("Content-Length"))
                content_type = self.headers.get("Content-Type", "")
                body = self.rfile.read(length)
                audio_path = parse_multipart_audio(body, content_type, length, temp_dir)
                try:
                    _validate_wav(audio_path)
                    text = runtime.transcribe(str(audio_path))
                finally:
                    # Best-effort cleanup: force-release any lingering file handles
                    # (audioread/librosa can leave the file open on parse errors on Windows).
                    import gc as _gc

                    _gc.collect()
                    for _ in range(3):
                        try:
                            audio_path.unlink(missing_ok=True)
                            break
                        except OSError:
                            _gc.collect()
                            time.sleep(0.2)
                self.send_json({"text": text})
            except ValueError as exc:
                # Client-side input problem (clip too short, invalid/empty WAV, ...).
                # Return 400 so the desktop client does NOT treat it as a dead
                # service and needlessly restart the whole model.
                self.send_json({"error": str(exc)}, status=400)
            except Exception as exc:
                traceback.print_exc()
                self.send_json({"error": str(exc)}, status=500)

        def log_message(self, format, *args):
            print(format % args, flush=True)

        def send_json(self, payload, status=200):
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

    return Handler


def main() -> int:
    configure_project_cache()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if hasattr(sys.stderr, "reconfigure"):
        sys.stderr.reconfigure(encoding="utf-8")

    parser = argparse.ArgumentParser(description="Keep a local ASR model warm and serve transcription over HTTP.")
    parser.add_argument("--provider", required=True, choices=["qwen3-asr", "sensevoice", "paraformer", "fun-asr-nano", "dolphin"])
    parser.add_argument("--model", required=True)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8188)
    parser.add_argument("--device", default="cuda:0")
    parser.add_argument("--dtype", default="bfloat16", choices=["bfloat16", "float16", "float32"])
    parser.add_argument("--language", default="Chinese")
    parser.add_argument("--max-new-tokens", type=int, default=256)
    parser.add_argument("--punctuation-model", default="")
    parser.add_argument("--max-memory-gpu", default="", help="GPU memory cap for qwen3-asr hybrid offload, e.g. 640MiB")
    parser.add_argument("--parent-pid", type=int, default=0, help="父进程 PID；该进程退出后本服务自动关闭，避免变成占用端口/显存的孤儿。")
    args = parser.parse_args()

    if args.parent_pid > 0:
        threading.Thread(
            target=watch_parent_process,
            args=(args.parent_pid,),
            name="parent-watch",
            daemon=True,
        ).start()

    temp_dir = Path(os.environ.get("TEMP", tempfile.gettempdir()))
    runtime = AsrRuntime(
        args.provider,
        args.model,
        args.device,
        args.dtype,
        args.language,
        args.max_new_tokens,
        args.punctuation_model,
        args.max_memory_gpu,
    )
    print(f"Loading ASR model: {args.provider} {runtime.model_path}", flush=True)
    runtime.load()
    if runtime.punctuation.model_path:
        print(f"Loading punctuation model: {runtime.punctuation.model_path}", flush=True)
    runtime.load_punctuation()
    print(f"ASR server ready: http://{args.host}:{args.port}", flush=True)

    server = ThreadingHTTPServer((args.host, args.port), make_handler(runtime, temp_dir))
    server.serve_forever()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
