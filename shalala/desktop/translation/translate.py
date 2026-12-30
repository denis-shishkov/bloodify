"""Translate lines locally using Argos model data. No network or file names from the input."""
import json
import sys
from pathlib import Path

import ctranslate2
import sentencepiece

root = Path(__file__).resolve().parent


def translate(lines, pair):
    folder = root / pair
    if pair == "en_ru":
        sp = sentencepiece.SentencePieceProcessor(model_file=str(folder / "sentencepiece.model"))
        encode = lambda s: sp.encode(s, out_type=str)
        decode = sp.decode
    else:
        from sacremoses import MosesTokenizer, MosesDetokenizer
        from subword_nmt.apply_bpe import BPE
        tokenizer = MosesTokenizer(lang="es")
        detokenizer = MosesDetokenizer(lang="en")
        with (folder / "bpe.model").open(encoding="utf-8") as f:
            bpe = BPE(f)
        encode = lambda s: bpe.process_line(tokenizer.tokenize(s, return_str=True)).split()
        decode = lambda tokens: detokenizer.detokenize(" ".join(tokens).replace("@@ ", "").split())
    model = ctranslate2.Translator(str(folder), device="cpu", compute_type="int8", intra_threads=3)
    pairs = list(dict.fromkeys(lines))
    results = model.translate_batch([encode(s) for s in pairs], max_batch_size=16,
                                    beam_size=2, max_decoding_length=160, max_input_length=192)
    lookup = {s: decode(r.hypotheses[0]) for s, r in zip(pairs, results)}
    return [lookup[s] for s in lines]


if __name__ == "__main__":
    data = json.load(sys.stdin.buffer)
    if data["lang"] not in ("es", "en", "auto") or len(data["lines"]) > 600:
        raise ValueError()
    texts = data["lines"]
    if data["lang"] == "auto":
        from langdetect import DetectorFactory, detect_langs, LangDetectException
        DetectorFactory.seed = 0
        sample = " ".join(dict.fromkeys(texts))[:10000]
        try:
            best = detect_langs(sample)[0] if len(sample) >= 30 else None
        except LangDetectException:
            best = None
        if not best or best.prob < 0.85 or best.lang not in ("en", "es"):
            print("[]")
            sys.exit(0)
        data["lang"] = best.lang
    if data["lang"] == "es":
        texts = translate(texts, "es_en")
    print(json.dumps(translate(texts, "en_ru")))
