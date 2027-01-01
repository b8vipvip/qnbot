import unittest
from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1] / "src/Bot/Knowledge/KnowledgeCenterV2RecordsPage.cs").read_text(encoding="utf-8")


class RecordPolicyEditorInheritanceTests(unittest.TestCase):
    def test_record_policy_editor_is_three_state_and_inherit_is_distinct_from_explicit_allow(self):
        editor = SOURCE.split("private sealed class RecordPolicyEditor", 1)[1].split("private static void AddBulkOption", 1)[0]
        self.assertIn("IsThreeState = true", editor)
        self.assertIn("box.Indeterminate += changed", editor)
        self.assertIn("value.RequireManualReview == true || value.AllowAutoDirectReply == false ? true", editor)
        self.assertIn("value.RequireManualReview == false || value.AllowAutoDirectReply == true ? false", editor)
        self.assertIn("value.AllowSemanticMatch.HasValue", editor)
        self.assertIn("value.AllowContextInheritance.HasValue", editor)
        self.assertIn("_product.IsChecked = value.RequireProductMatch;", editor)
        self.assertIn("_conditions.IsChecked = value.RequireConditions;", editor)
        self.assertIn("_order.IsChecked = value.RequireOrderMatch;", editor)
        self.assertIn("_image.IsChecked = value.RequireImageEvidence;", editor)
        self.assertIn("value.RequireManualReview = _manual.IsChecked;", editor)
        self.assertIn("value.AllowAutoDirectReply = _manual.IsChecked.HasValue", editor)
        self.assertIn("value.AllowSemanticMatch = _exact.IsChecked.HasValue", editor)
        self.assertIn("value.AllowContextInheritance = _noContext.IsChecked.HasValue", editor)
        self.assertIn("value.RequireProductMatch = _product.IsChecked;", editor)
        self.assertIn("value.RequireConditions = _conditions.IsChecked;", editor)
        self.assertIn("value.RequireOrderMatch = _order.IsChecked;", editor)
        self.assertIn("value.RequireImageEvidence = _image.IsChecked;", editor)
        self.assertNotIn("value.AllowSemanticMatch = _exact.IsChecked != true;", editor)

    def test_single_and_bulk_policy_editors_explain_inheritance_and_keep_general_default(self):
        self.assertIn("适用范围校验与知识策略（默认继承上级策略）", SOURCE)
        self.assertIn("横线 = 继承店铺/商品/分类策略", SOURCE)
        self.assertIn("未勾选 = 明确关闭该限制", SOURCE)
        self.assertIn("bulkPolicy.Load(null);", SOURCE)
        self.assertIn("bulkPolicy.Read(true)", SOURCE)
