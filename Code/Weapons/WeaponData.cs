using KOTH;

/// <summary>
/// What slot is this equipment for?
/// </summary>
public enum EEquipmentSlot
{
	Undefined = 0,
	Primary = 1,
	Secondary = 2,
}

/// <summary>
/// A resource definition for a piece of equipment. This could be a weapon, or a deployable, or a gadget, or a grenade.. Anything really.
/// </summary>
[AssetType(Name = "Equipment Item", Extension = "equip", Category = "KOTH", IconColor = "#5877E0")]
public partial class EquipmentResource : GameResource
{
	// [GameResource] used to take the icon as attribute args; [AssetType] gets it from this override instead.
	protected override Bitmap CreateAssetTypeIcon(int width, int height)
	{
		return CreateSimpleAssetTypeIcon("track_changes", width, height, "#5877E0");
	}

	[Category("Base")] public string Name { get; set; } = "My Equipment";
	[Category("Base")] public string Description { get; set; } = "";
	[Category("Base")] public EEquipmentSlot Slot { get; set; }
	[Category("Prefabs")] public GameObject WorldPrefab { get; set; }
	[Category("Prefabs")] public GameObject ViewModelPrefab { get; set; }
}
