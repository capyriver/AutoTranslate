"""Inference scheduling.

Three lanes (asr, mt, tts), each one worker thread with a priority queue, so recognition of the
next clause overlaps with translation and synthesis of the previous one (CTranslate2, llama.cpp and
torch all release the GIL inside kernels). Within a lane:
  - lower priority number runs first; FIFO among equals keeps each direction's clauses in order;
  - a job with a `supersede` key replaces a queued job with the same key (stale partial decodes are
    dropped, never committed speech: final decodes, translations and synthesis have no key);
  - every job records queue wait and run time for the metrics.
"""
from __future__ import annotations

import heapq
import itertools
import threading
import time
from concurrent.futures import Future

# Priorities (lower runs first).
P_TTS_FIRST = 0
P_ASR_FINAL = 1
P_MT = 2
P_TTS = 3
P_ASR_PARTIAL = 5


class Job:
    __slots__ = ("priority", "seq", "fn", "future", "key", "enqueued", "cancelled", "tag")

    def __init__(self, priority, seq, fn, key, tag):
        self.priority, self.seq, self.fn, self.key, self.tag = priority, seq, fn, key, tag
        self.future: Future = Future()
        self.enqueued = time.perf_counter()
        self.cancelled = False

    def __lt__(self, other):
        return (self.priority, self.seq) < (other.priority, other.seq)


class Lane:
    def __init__(self, name: str, on_error=None):
        self.name = name
        self.heap: list[Job] = []
        self.keys: dict[str, Job] = {}
        self.cv = threading.Condition()
        self.closed = False
        self.counter = itertools.count()
        self.busy = False
        self.stats = {"done": 0, "superseded": 0, "errors": 0, "wait_total": 0.0, "run_total": 0.0}
        self.on_error = on_error
        self.thread = threading.Thread(target=self._run, name=f"lane-{name}", daemon=True)
        self.thread.start()

    def submit(self, fn, priority: int, key: str | None = None, tag: str = "") -> Future:
        job = Job(priority, next(self.counter), fn, key, tag)
        with self.cv:
            if self.closed:
                job.future.cancel()
                return job.future
            if key is not None and key in self.keys:
                old = self.keys[key]
                old.cancelled = True
                old.future.cancel()
                self.stats["superseded"] += 1
            if key is not None:
                self.keys[key] = job
            heapq.heappush(self.heap, job)
            self.cv.notify()
        return job.future

    def depth(self) -> int:
        with self.cv:
            return sum(1 for j in self.heap if not j.cancelled) + (1 if self.busy else 0)

    def cancel_tag(self, tag: str) -> int:
        n = 0
        with self.cv:
            for j in self.heap:
                if j.tag == tag and not j.cancelled:
                    j.cancelled = True
                    j.future.cancel()
                    n += 1
        return n

    def close(self) -> None:
        with self.cv:
            self.closed = True
            for j in self.heap:
                j.cancelled = True
                j.future.cancel()
            self.heap.clear()
            self.cv.notify_all()

    def _run(self) -> None:
        while True:
            with self.cv:
                while not self.heap and not self.closed:
                    self.cv.wait()
                if self.closed:
                    return
                job = heapq.heappop(self.heap)
                if job.key is not None and self.keys.get(job.key) is job:
                    del self.keys[job.key]
                if job.cancelled:
                    continue
                self.busy = True
            start = time.perf_counter()
            try:
                if job.future.set_running_or_notify_cancel():
                    job.future.set_result(job.fn())
            except BaseException as e:  # noqa: BLE001 - reported through the future
                self.stats["errors"] += 1
                if not job.future.done():
                    job.future.set_exception(e)
                if self.on_error:
                    self.on_error(self.name, e)
            finally:
                end = time.perf_counter()
                self.stats["done"] += 1
                self.stats["wait_total"] += start - job.enqueued
                self.stats["run_total"] += end - start
                with self.cv:
                    self.busy = False


class Scheduler:
    def __init__(self, on_error=None):
        self.lanes = {n: Lane(n, on_error) for n in ("asr", "mt", "tts")}

    def submit(self, lane: str, fn, priority: int, key: str | None = None, tag: str = "") -> Future:
        return self.lanes[lane].submit(fn, priority, key, tag)

    def depths(self) -> dict[str, int]:
        return {n: l.depth() for n, l in self.lanes.items()}

    def cancel_tag(self, tag: str) -> int:
        return sum(l.cancel_tag(tag) for l in self.lanes.values())

    def close(self) -> None:
        for l in self.lanes.values():
            l.close()

    def stats(self) -> dict:
        return {n: dict(l.stats, depth=l.depth()) for n, l in self.lanes.items()}
