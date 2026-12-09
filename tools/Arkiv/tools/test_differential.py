from __future__ import annotations

import collections
import unittest

import differential


class LoneAnswerTests(unittest.TestCase):
    def answer(self, response: object) -> dict[str, object]:
        responses = [response]
        by_id = {r["id"]: r for r in responses if isinstance(r, dict) and type(r.get("id")) is int}
        answers = collections.Counter(r["id"] for r in responses if isinstance(r, dict) and type(r.get("id")) is int)
        return differential.lone_answer(1, by_id, answers, responses)

    def test_preserves_result_and_valid_errors(self) -> None:
        cases = [
            {"id": 1, "result": None},
            {"id": 1, "result": {"value": 1}},
            {"id": 1, "error": {"code": -32000, "message": "failed"}},
            {"id": 1, "error": {"code": -32000, "message": "failed", "data": ["detail"]}},
        ]
        for response in cases:
            with self.subTest(response=response):
                self.assertEqual(self.answer(response), response)

    def test_normalizes_unexpected_error_shapes(self) -> None:
        cases = [
            None,
            "failed",
            [],
            {},
            {"message": "failed"},
            {"code": True, "message": "failed"},
            {"code": -32000, "message": 1},
        ]
        for error in cases:
            with self.subTest(error=error):
                answer = self.answer({"id": 1, "error": error})
                self.assertIsInstance(answer["error"], dict)
                self.assertIsInstance(answer["error"].get("message"), str)

    def test_keeps_duplicate_and_exclusivity_errors(self) -> None:
        duplicate = [{"id": 1, "result": 1}, {"id": 1, "result": 2}]
        by_id = {response["id"]: response for response in duplicate}
        answers = collections.Counter(response["id"] for response in duplicate)
        self.assertIn("responses for one request", differential.lone_answer(1, by_id, answers, duplicate)["error"]["message"])

        both = {"id": 1, "result": None, "error": {"code": -32000, "message": "failed"}}
        self.assertIn("not exactly one", self.answer(both)["error"]["message"])


if __name__ == "__main__":
    unittest.main()
