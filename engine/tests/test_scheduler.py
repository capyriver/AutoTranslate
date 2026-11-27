import threading
import time

from cicada_engine.scheduler import Lane, Scheduler


def test_priority_order_and_fifo():
    lane = Lane("t")
    gate = threading.Event()
    order = []
    lane.submit(lambda: gate.wait(2), 0)          # occupy the worker
    time.sleep(0.05)
    lane.submit(lambda: order.append("low"), 5)
    lane.submit(lambda: order.append("hi1"), 1)
    lane.submit(lambda: order.append("hi2"), 1)
    f = lane.submit(lambda: order.append("mid"), 3)
    gate.set()
    f.result(2)
    time.sleep(0.1)
    assert order == ["hi1", "hi2", "mid", "low"]
    lane.close()


def test_supersede_drops_stale_partials_only():
    lane = Lane("t")
    gate = threading.Event()
    ran = []
    lane.submit(lambda: gate.wait(2), 0)
    time.sleep(0.05)
    f1 = lane.submit(lambda: ran.append("p1"), 5, key="out-partial")
    f2 = lane.submit(lambda: ran.append("p2"), 5, key="out-partial")
    f3 = lane.submit(lambda: ran.append("final"), 1)
    gate.set()
    f2.result(2)
    f3.result(2)
    assert f1.cancelled()
    assert ran == ["final", "p2"]
    assert lane.stats["superseded"] == 1
    lane.close()


def test_errors_reported_not_fatal():
    errs = []
    s = Scheduler(on_error=lambda lane, e: errs.append((lane, str(e))))
    f = s.submit("asr", lambda: 1 / 0, 1)
    try:
        f.result(2)
    except ZeroDivisionError:
        pass
    assert s.submit("asr", lambda: 42, 1).result(2) == 42
    assert errs and errs[0][0] == "asr"
    s.close()


def test_close_cancels_pending():
    s = Scheduler()
    gate = threading.Event()
    s.submit("tts", lambda: gate.wait(1), 0)
    time.sleep(0.05)
    pending = s.submit("tts", lambda: None, 1)
    s.close()
    gate.set()
    assert pending.cancelled()
