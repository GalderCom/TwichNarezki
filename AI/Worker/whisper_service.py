import os
import sys
import json
import sysconfig
from pathlib import Path

# Пути к CUDA-библиотекам внутри виртуального окружения.
site_packages = Path(sysconfig.get_paths()["purelib"])
cuda_packages = [
    "nvidia/cublas/bin",
    "nvidia/cuda_runtime/bin",
    "nvidia/cudnn/bin"
]
dll_directories = []

for package in cuda_packages:
    dll_path = site_packages / package
    if dll_path.exists():
        os.add_dll_directory(str(dll_path))
        dll_directories.append(str(dll_path))

from faster_whisper import WhisperModel


def main():
    if len(sys.argv) < 2:
        print("Использование: whisper_service.py audio.wav [output.json]")
        sys.exit(2)

    audio_path = Path(sys.argv[1])
    if not audio_path.is_file():
        print(f"Аудиофайл не найден: {audio_path}")
        sys.exit(2)

    output_path = (
        Path(sys.argv[2])
        if len(sys.argv) >= 3
        else audio_path.with_suffix(".transcript.json")
    )

    print("CUDA DLL:")
    for directory in dll_directories:
        print(directory)

    print("Загружаю модель Whisper medium...")
    model = WhisperModel(
        "medium",
        device="cuda",
        compute_type="float16"
    )

    print("Распознаю речь с временными метками слов...")
    segments, info = model.transcribe(
        str(audio_path),
        language="ru",
        beam_size=5,
        vad_filter=True,
        vad_parameters={
            # Не отбрасываем короткие реплики и отдельные эмоциональные слова.
            "min_speech_duration_ms": 100,
            "speech_pad_ms": 250
        },
        # Подсказываем модели домен речи, не подменяя содержание записи.
        initial_prompt=(
            "Русская разговорная речь на Twitch, игровой стрим и общение с чатом. "
            "Возможна грубая и нецензурная лексика: блядь, блять, бля, ебать, "
            "заебал, выебал, уебок, хуй, хуёво, пиздец, пизда, сука, нахуй. "
            "Точно записывай произнесённые слова, не смягчай и не пропускай их."
        ),
        word_timestamps=True
    )

    results = []
    print(f"Язык: {info.language}")
    print(f"Длительность: {info.duration:.2f} сек.")
    print("----- РАСПОЗНАННЫЙ ТЕКСТ -----")

    for segment in segments:
        words = []
        for word in (segment.words or []):
            if word.start is None or word.end is None:
                continue
            words.append({
                "start": round(float(word.start), 3),
                "end": round(float(word.end), 3),
                "word": (word.word or "").strip(),
                "probability": round(float(word.probability), 4)
            })

        item = {
            "start": round(float(segment.start), 3),
            "end": round(float(segment.end), 3),
            "text": segment.text.strip(),
            "words": words
        }
        results.append(item)

        print(f"[{item['start']:.2f} - {item['end']:.2f}] {item['text']}")

    document = {
        "language": info.language,
        "duration": round(float(info.duration), 3),
        "segments": results
    }

    output_path.parent.mkdir(parents=True, exist_ok=True)
    with output_path.open("w", encoding="utf-8") as file:
        json.dump(document, file, ensure_ascii=False, indent=2)

    word_count = sum(len(segment["words"]) for segment in results)
    print(f"Распознано фрагментов: {len(results)}")
    print(f"Получено слов с временными метками: {word_count}")
    print(f"JSON сохранён: {output_path}")


if __name__ == "__main__":
    main()
