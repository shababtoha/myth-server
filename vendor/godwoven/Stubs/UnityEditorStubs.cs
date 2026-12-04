namespace UnityEditor
{
    public static class AssetDatabase
    {
        public static T LoadAssetAtPath<T>(string assetPath) where T : class
        {
            return Godwoven.RulesTests.UnityYamlAssets.Load<T>(assetPath);
        }
    }
}
