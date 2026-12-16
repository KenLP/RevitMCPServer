import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { join } from "node:path";

const SRC = join(__dirname, "..");
const COMMANDS = join(SRC, "..", "..", "RevitMCP.Core", "Commands");

// Writes that fill data.alsoAffected: the C# command and the tool description must both say so.
const REPORTING: Record<string, string> = {
  delete_elements: "DeleteElements", move_element: "MoveElement", rotate_element: "RotateElement",
  set_parameter: "SetParameter", set_parameter_batch: "SetParameterBatch", update_where: "UpdateWhere",
  import_parameters: "ImportParameters", set_level_elevation: "SetLevelElevation",
};

describe("alsoAffected", () => {
  const parts = readFileSync(join(SRC, "index.ts"), "utf8").split(/(?=server\.tool\(\s*")/).slice(1);

  it.each(Object.entries(REPORTING))("%s reports it and its tool says so", (command, cls) => {
    expect(readFileSync(join(COMMANDS, `${cls}Command.cs`), "utf8")).toContain("[SideEffects.Key]");
    const tool = parts.find((p) => p.startsWith(`server.tool("revit_${command}"`));
    expect(tool).toContain("ALSO_AFFECTED");
  });

  it("no other tool claims it", () => {
    const claiming = parts.filter((p) => p.includes("ALSO_AFFECTED")).map((p) => p.match(/"revit_(\w+)"/)![1]);
    expect(claiming.sort()).toEqual(Object.keys(REPORTING).sort());
  });
});
