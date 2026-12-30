"""Install optional CPU translation next to the Windows player."""
import hashlib
import shutil
import subprocess
import tempfile
import urllib.request
import venv
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
MODELS = {
    "en_ru": "591d743ae103752b88ffc38785c50421320f4eff93c8967e0d3d2e14d4e27811",
    "es_en": "c54df2b62fceaf54a3ce5d97db6bf56efd7940063329f6778f4212d2acb370d4",
}


def extract(pair, archive):
    with archive.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != MODELS[pair]:
            raise ValueError(f"Unexpected checksum for {pair}")
    folder = ROOT / pair
    folder.mkdir(exist_ok=True)
    with zipfile.ZipFile(archive) as package:
        for member in package.namelist():
            name = Path(member).name
            if name in {"config.json", "metadata.json", "model.bin", "README.md", "LICENSE",
                        "sentencepiece.model", "bpe.model", "shared_vocabulary.json"}:
                with package.open(member) as source, (folder / name).open("wb") as target:
                    shutil.copyfileobj(source, target)


if __name__ == "__main__":
    venv.create(ROOT / "env", with_pip=True)
    subprocess.run([ROOT / "env/Scripts/python.exe", "-m", "pip", "install",
                    "ctranslate2==4.9.5", "sentencepiece==0.2.3",
                    "sacremoses==0.2.0", "subword-nmt==0.3.8", "langdetect==1.0.9"], check=True)
    with tempfile.TemporaryDirectory() as tmp:
        for pair in MODELS:
            path = Path(tmp) / f"{pair}.argosmodel"
            url = f"https://argos-net.com/v1/translate-{pair}-1_9.argosmodel"
            with urllib.request.urlopen(url, timeout=90) as response, path.open("wb") as out:
                shutil.copyfileobj(response, out)
            extract(pair, path)
