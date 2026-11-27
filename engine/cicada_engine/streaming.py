"""Incremental recognition: decide which words are *stable* while the speaker is still talking.

LocalAgreement-2 (Macháček et al., "Turning Whisper into Real-Time Transcription System", 2023):
the growing utterance is re-decoded every step; a word is committed once two consecutive passes
agree on it. Committed words never change. Committed words are cut into *clauses* that are safe to
translate on their own (a sentence end, or a comma/connective boundary with enough words), so
translation and speech start before the speaker finishes, without speaking unstable guesses.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field

from .guards import normalize_words

# A clause may be sent early at these boundaries. Russian puts verbs late and English early, so a
# clause must be long enough to carry its verb; sentence ends always qualify.
SENTENCE_END = re.compile(r"[.!?…]$")
SOFT_END = re.compile(r"[,;:—–]$")
CONNECTIVES = {
    "ru": {"и", "а", "но", "или", "потому", "поэтому", "что", "чтобы", "если", "когда", "который", "которая", "которые", "где", "так"},
    "en": {"and", "but", "or", "because", "so", "that", "which", "who", "if", "when", "where", "while"},
}


@dataclass
class Word:
    text: str          # as printed by the recognizer, with punctuation
    start: float       # seconds from the utterance start
    end: float
    prob: float = 1.0

    @property
    def key(self) -> str:
        n = normalize_words(self.text)
        return n[0] if n else self.text.lower()


@dataclass
class Clause:
    text: str
    words: list[Word]
    final: bool                      # the utterance ended (VAD silence) with this clause
    uncertain: list[str] = field(default_factory=list)

    @property
    def end(self) -> float:
        return self.words[-1].end if self.words else 0.0


class LocalAgreement:
    """Holds one utterance's hypotheses and returns newly committed words after each pass."""

    def __init__(self, min_soft_words: int = 5, uncertain_prob: float = 0.45, connectives: bool = True):
        self.connectives = connectives      # cut before "and/but/что/если…" (needs a context-aware translator)
        self.committed: list[Word] = []
        self.previous: list[Word] = []
        self.emitted = 0                     # committed words already handed out in clauses
        self.min_soft_words = min_soft_words
        self.uncertain_prob = uncertain_prob

    def reset(self) -> None:
        self.committed, self.previous, self.emitted = [], [], 0

    def update(self, hypothesis: list[Word]) -> list[Word]:
        """Feed a full re-decode of the utterance; returns words newly committed by agreement."""
        n = len(self.committed)
        # The new pass must still start with what was committed; if it diverged inside the
        # committed part (rare), keep ours and only look at what comes after it.
        tail_new = hypothesis[n:] if self._prefix_matches(hypothesis) else self._realign(hypothesis)
        tail_old = self.previous[n:] if self._prefix_matches(self.previous) else []
        agreed: list[Word] = []
        for a, b in zip(tail_old, tail_new):
            if a.key != b.key:
                break
            # Keep the newer pass's spelling and timing (it saw more audio); its probability too.
            agreed.append(Word(b.text, b.start, b.end, min(a.prob, b.prob)))
        self.committed.extend(agreed)
        self.previous = hypothesis
        return agreed

    def finish(self, hypothesis: list[Word]) -> list[Word]:
        """The utterance ended: the final decode is committed whole."""
        n = len(self.committed)
        tail = hypothesis[n:] if self._prefix_matches(hypothesis) else self._realign(hypothesis)
        self.committed.extend(tail)
        self.previous = hypothesis
        return tail

    def _prefix_matches(self, hyp: list[Word]) -> bool:
        n = len(self.committed)
        return len(hyp) >= n and all(a.key == b.key for a, b in zip(self.committed, hyp[:n]))

    def _realign(self, hyp: list[Word]) -> list[Word]:
        # Find where the committed text ends inside the new hypothesis by time.
        if not self.committed:
            return hyp
        t = self.committed[-1].end
        return [w for w in hyp if w.start >= t - 0.05]

    def clauses(self, lang: str, final: bool) -> list[Clause]:
        """Cut committed-but-unspoken words into translatable clauses."""
        out: list[Clause] = []
        pending = self.committed[self.emitted:]
        start = 0
        for i, w in enumerate(pending):
            size = i + 1 - start
            nxt = pending[i + 1] if i + 1 < len(pending) else None
            if SENTENCE_END.search(w.text.strip()) and size >= 1:
                cut = True
            elif SOFT_END.search(w.text.strip()) and size >= self.min_soft_words:
                cut = True
            elif self.connectives and nxt is not None and nxt.key in CONNECTIVES.get(lang, set()) and size >= self.min_soft_words + 2:
                cut = True
            else:
                cut = False
            if cut:
                out.append(self._clause(pending[start:i + 1], final=False))
                start = i + 1
        if final and start < len(pending):
            out.append(self._clause(pending[start:], final=True))
            start = len(pending)
        elif final and out:
            out[-1].final = True
        self.emitted += start
        return out

    def pending_text(self) -> str:
        """Committed and still-unstable words not yet emitted: the live subtitle."""
        rest = self.committed[self.emitted:] + self.previous[len(self.committed):]
        return " ".join(w.text.strip() for w in rest)

    def _clause(self, words: list[Word], final: bool) -> Clause:
        text = " ".join(w.text.strip() for w in words)
        return Clause(text, list(words), final, [w.text.strip() for w in words if w.prob < self.uncertain_prob])
