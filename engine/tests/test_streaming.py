from cicada_engine.streaming import LocalAgreement, Word


def W(text, i, p=0.9):
    return Word(text, i * 0.3, i * 0.3 + 0.25, p)


def words(s, p=0.9):
    return [W(t, i, p) for i, t in enumerate(s.split())]


def test_agreement_commits_only_what_two_passes_agree_on():
    a = LocalAgreement()
    assert a.update(words("I think")) == []
    got = a.update(words("I think that we"))
    assert [w.text for w in got] == ["I", "think"]
    got = a.update(words("I think that we should go"))
    assert [w.text for w in got] == ["that", "we"]
    # A revision of unstable words is never committed.
    got = a.update(words("I think that we could go home"))
    assert got == []
    assert [w.text for w in a.committed] == ["I", "think", "that", "we"]


def test_punctuation_differences_still_agree():
    a = LocalAgreement()
    a.update(words("Привет как дела"))
    got = a.update(words("Привет, как дела?"))
    assert [w.text for w in got] == ["Привет,", "как", "дела?"]


def test_clauses_cut_at_sentence_end_and_final():
    a = LocalAgreement(min_soft_words=3)
    a.update(words("Hello there. How are you doing today"))
    a.update(words("Hello there. How are you doing today my friend"))
    cl = a.clauses("en", final=False)
    assert [c.text for c in cl] == ["Hello there."]
    a.finish(words("Hello there. How are you doing today my friend?"))
    cl = a.clauses("en", final=True)
    assert [c.text for c in cl] == ["How are you doing today my friend?"]
    assert cl[-1].final


def test_nothing_emitted_twice():
    a = LocalAgreement(min_soft_words=3)
    seen = []
    hyps = ["Мы пойдём", "Мы пойдём в кино,", "Мы пойдём в кино, если будет", "Мы пойдём в кино, если будет время."]
    for h in hyps:
        a.update(words(h))
        seen += [c.text for c in a.clauses("ru", False)]
    a.finish(words(hyps[-1]))
    seen += [c.text for c in a.clauses("ru", True)]
    assert " ".join(seen) == "Мы пойдём в кино, если будет время."


def test_uncertain_words_flagged():
    a = LocalAgreement()
    hyp = [W("Карпендо", 0, 0.2), W("пришёл.", 1, 0.95)]
    a.update(hyp)
    a.finish(hyp)
    cl = a.clauses("ru", True)
    assert cl[0].uncertain == ["Карпендо"]


def test_no_connective_cuts_without_context_translator():
    a = LocalAgreement(min_soft_words=3, connectives=False)
    s = "research has shown that there are two pools hidden and expressed"
    a.update(words(s))
    a.update(words(s))
    assert a.clauses("en", final=False) == []
    b = LocalAgreement(min_soft_words=3, connectives=True)
    b.update(words(s))
    b.update(words(s))
    assert [c.text for c in b.clauses("en", final=False)] == ["research has shown that there are two pools hidden"]
