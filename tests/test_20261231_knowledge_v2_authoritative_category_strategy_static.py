from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def read(path):
    return (ROOT / path).read_text(encoding="utf-8-sig")


def test_category_policy_uses_only_authoritative_shop_catalog_ids():
    parser = read("src/Bot/ChromeNs/ShopCatalogMtopReader.cs")
    catalog = read("src/Bot/ChromeNs/ShopProductCatalogService.cs")
    policy = read("src/Bot/Knowledge/KnowledgeV2RecordPolicy.cs")
    repository = read("src/Bot/Knowledge/KnowledgeEngineV2.Repository.cs")
    resolver = read("src/Bot/Knowledge/KnowledgeV2StrategyResolver.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")

    assert 'CategoryId = NormalizeCategoryId(Value(Read(value,' in parser
    assert '"categoryId", "category_id", "leafCategoryId", "leaf_category_id", "catId", "cat_id"' in parser
    assert "value.All(char.IsDigit)" in parser
    assert "value.Any(x => x != '0')" in parser
    assert "Display labels and manually-added products are not IDs" in catalog
    assert "TryResolveCategoryIdsForShopId" in catalog
    assert "ResolveRuntimeByShopId" in catalog
    assert "ShopSettingsScope.Enter(shop, false)" in catalog
    assert 'snapshot.Partial || !string.Equals(snapshot.Source' in catalog
    assert '"mtop.tmall.sell.pc.manage.async"' in catalog
    assert "!x.ManuallyAdded" in catalog
    assert "CategoryIndexes" in catalog
    assert "rawIds.Any(x => x.Length < 6 || x.Length > 20 || !x.All(char.IsDigit))" in catalog
    assert "query.StrategyRules.Any(x => x != null && x.Enabled && x.Scope == \"category\")" in policy
    assert "拒绝绕过类目策略" in policy
    assert 'var entity = "category:" + categoryId' in policy
    assert "KnowledgeV2StrategyResolver.Resolve(" in policy
    assert "ResolveStrategyForRecord(" in repository
    assert "x != null && x.Enabled" in resolver
    assert "CalculateAliasSimilarity(record, query)" in index
    assert "if (!IsQuestionLikeBuyerText(aliasQuestion))" in index
    assert "alias = Math.Min(alias, 0.90)" in index
    assert "Explicit interrogatives" in index
    assert "IsQuestionLikeBuyerText(left)" in index
    assert "IsQuestionLikeBuyerText(right)" in index


def test_category_policy_never_infers_ids_from_titles_or_partial_catalogs():
    parser = read("src/Bot/ChromeNs/ShopCatalogMtopReader.cs")
    catalog = read("src/Bot/ChromeNs/ShopProductCatalogService.cs")
    index = read("src/Bot/Knowledge/KnowledgeEngineV2.Service.Index.cs")
    assert "CategoryId = NormalizeCategoryId" in parser
    assert "ProductCategory" not in catalog
    assert "ProductCategoryName" not in catalog
    assert "snapshot.Partial" in catalog
    assert "rawIds.Any" in catalog
    assert "IsQuestionLikeBuyerText" in index
    assert "CategoryId.Any(value => value != '0')" in catalog
    assert "return false;" in catalog
