import * as React from "react"
import { cva, type VariantProps } from "class-variance-authority"
import { cn } from "@/lib/utils"
import { Slot } from "radix-ui"

const buttonVariants = cva(
  "inline-flex shrink-0 items-center justify-center gap-1.5 rounded-md text-sm font-medium whitespace-nowrap transition-colors duration-150 ease-out disabled:pointer-events-none disabled:opacity-50 aria-disabled:cursor-not-allowed aria-disabled:opacity-50 aria-invalid:border-danger [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4",
  {
    variants: {
      variant: {
        default: "bg-primary text-primary-foreground hover:bg-primary/90 disabled:bg-muted disabled:text-muted-foreground disabled:opacity-100 aria-disabled:bg-muted aria-disabled:hover:bg-muted aria-disabled:text-muted-foreground aria-disabled:opacity-100",
        outline: "border border-input bg-card text-foreground hover:bg-accent aria-disabled:hover:bg-card",
        ghost: "text-foreground hover:bg-accent aria-disabled:hover:bg-transparent",
        destructive: "border border-input bg-card text-danger hover:bg-danger-container aria-disabled:hover:bg-card",
        "destructive-ghost": "text-danger hover:bg-danger-container aria-disabled:hover:bg-transparent",
        /** Filled danger, only for the confirm button of a destructive dialog. */
        "destructive-solid": "bg-danger text-white hover:bg-danger/90 dark:text-danger-container aria-disabled:bg-muted aria-disabled:hover:bg-muted aria-disabled:text-muted-foreground aria-disabled:opacity-100",
        link: "h-auto px-0 link",
      },
      size: {
        default: "h-8 px-3 has-[>svg]:px-2.5 pointer-coarse:h-10",
        sm: "h-7 px-2.5 text-[0.8125rem] has-[>svg]:px-2 [&_svg:not([class*='size-'])]:size-3.5 pointer-coarse:h-10",
        lg: "h-10 px-4 has-[>svg]:px-3.5 pointer-coarse:h-11",
        icon: "size-8 pointer-coarse:size-10",
        "icon-sm": "size-7 pointer-coarse:size-10",
      },
    },
    defaultVariants: {
      variant: "default",
      size: "default",
    },
  }
)

function Button({
  className,
  variant = "default",
  size = "default",
  asChild = false,
  ...props
}: React.ComponentProps<"button"> &
  VariantProps<typeof buttonVariants> & {
    asChild?: boolean
  }) {
  const Comp = asChild ? Slot.Root : "button"

  return (
    <Comp
      data-slot="button"
      data-variant={variant}
      data-size={size}
      className={cn(buttonVariants({ variant, size, className }))}
      {...props}
    />
  )
}

export { Button, buttonVariants }
