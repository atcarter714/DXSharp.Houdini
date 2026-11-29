import hou


def main():
    node = hou.node("/stage").createNode("usdrender_rop")
    try:
        for parm in node.parms():
            if parm.parmTemplate().label() != "Render Delegate":
                continue
            if "DXSharpRendererPlugin" in parm.menuItems():
                print("PASS: DXSharp (Preview) is available in the USD Render ROP menu.")
                return
            raise RuntimeError(f"Render Delegate menu items: {parm.menuItems()}")
        raise RuntimeError("Render Delegate parameter not found")
    finally:
        node.destroy()


if __name__ == "__main__":
    main()
